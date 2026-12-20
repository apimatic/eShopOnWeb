using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Identity of the JWT-authenticated shopper, resolved from the token's user name.</summary>
public sealed record ShopperIdentity(string UserId, string Email, string FirstName, string LastName);

/// <summary>Invalid subscription input (for example, an unknown plan handle).</summary>
public sealed class SubscriptionRequestException : Exception
{
    public SubscriptionRequestException(string message) : base(message) { }
}

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken);
    Task<SubscriptionDto> SubscribeAsync(ShopperIdentity shopper, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDto>> ListForShopperAsync(ShopperIdentity shopper, CancellationToken cancellationToken);
}

/// <summary>
/// Orchestrates Maxio as the billing system of record. Customer and subscription
/// references are derived from the eShopOnWeb user id and plan handle, so no local
/// persistence of the mapping is required.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly Regex ValidHandle = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,99}$", RegexOptions.Compiled);

    private readonly IMaxioClient _maxio;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly IMemoryCache _cache;
    private readonly KeyedAsyncLock _locks;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(IMaxioClient maxio, IOptions<MaxioSettings> settings, IMemoryCache cache,
        KeyedAsyncLock locks, ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _settings = settings;
        _cache = cache;
        _locks = locks;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsForFamilyAsync(_settings.Value.ProductFamilyHandle, cancellationToken);
        return products
            .Where(p => string.IsNullOrEmpty(p.ArchivedAt) && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(p => new SubscriptionPlanDto
            {
                Handle = p.Handle!,
                Name = p.Name ?? p.Handle!,
                Description = p.Description,
                Price = p.PriceInCents / 100m,
                PricePointHandle = p.ProductPricePointHandle,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit ?? "month"
            })
            .ToList();
    }

    public async Task<SubscriptionDto> SubscribeAsync(ShopperIdentity shopper, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle) || !ValidHandle.IsMatch(planHandle))
        {
            throw new SubscriptionRequestException("A valid planHandle is required.");
        }

        var plans = await ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new SubscriptionRequestException($"Plan '{planHandle}' is not available in the configured catalog.");
        }

        var customerReference = CustomerReference(shopper.UserId);

        // Hold a per-shopper lock across lookup + create. Maxio's unique customer
        // reference provides cross-process protection for the same interval.
        using var gate = await _locks.AcquireAsync(customerReference, cancellationToken);

        var customer = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            var customerToken = UniquenessToken($"customer:{customerReference}");
            try
            {
                customer = await _maxio.CreateCustomerAsync(
                    shopper.FirstName, shopper.LastName, shopper.Email, customerReference,
                    customerToken, cancellationToken);
            }
            catch (MaxioConflictException)
            {
                customer = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken)
                    ?? throw new MaxioConflictException(System.Net.HttpStatusCode.Conflict,
                        "Maxio reports a duplicate customer but the customer could not be found.");
            }
        }

        var subscriptionReference = SubscriptionReference(shopper.UserId, plan.Handle);
        var existing = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation("Shopper {UserId} already subscribed to {Plan}; returning existing subscription", shopper.UserId, plan.Handle);
            var confirmedExisting = await _maxio.ReadSubscriptionAsync(existing.Id, cancellationToken);
            return Map(confirmedExisting, alreadySubscribed: true);
        }

        var (created, recovered) = await CreateWithRecoveryAsync(customer.Id, plan.Handle, subscriptionReference, cancellationToken);
        var confirmed = await _maxio.ReadSubscriptionAsync(created.Id, cancellationToken);
        if (!recovered)
        {
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} for shopper {UserId}", confirmed.Id, shopper.UserId);
        }
        return Map(confirmed, alreadySubscribed: recovered);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListForShopperAsync(ShopperIdentity shopper, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(CustomerReference(shopper.UserId), cancellationToken);
        if (customer is null) return Array.Empty<SubscriptionDto>();

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(s => Map(s, alreadySubscribed: false)).ToList();
    }

    private async Task<(MaxioSubscription Subscription, bool Recovered)> CreateWithRecoveryAsync(
        long customerId, string planHandle, string reference, CancellationToken cancellationToken)
    {
        // A deterministic token is safe to resend after a timeout: Maxio treats a repeat
        // within 60 minutes as a duplicate rather than charging twice.
        var token = UniquenessToken($"subscription:{reference}");
        var paymentCollectionMethod = await GetPaymentCollectionMethodAsync(cancellationToken);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                var created = await _maxio.CreateSubscriptionAsync(customerId, planHandle, reference,
                    paymentCollectionMethod, token, cancellationToken);
                return (created, Recovered: false);
            }
            catch (MaxioConflictException)
            {
                var found = await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (found is not null) return (found, Recovered: true);
                if (attempt == 2) throw;
            }
            catch (Exception ex) when (ex is HttpRequestException ||
                                       (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // A timeout does not tell us whether Maxio created the subscription.
                var found = await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (found is not null) return (found, Recovered: true);
                if (attempt == 2) throw;
            }
        }

        throw new InvalidOperationException("Unable to create the Maxio subscription.");
    }

    /// <summary>
    /// Chooses the payment collection method supported by the target site. Maxio validates
    /// this against the site's architecture: remittance for Relationship Invoicing sites,
    /// invoice for legacy statement sites. Both avoid collecting card details at signup.
    /// </summary>
    private async Task<string> GetPaymentCollectionMethodAsync(CancellationToken cancellationToken)
    {
        return await _cache.GetOrCreateAsync("maxio:payment-collection-method", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1);
            var site = await _maxio.ReadSiteAsync(cancellationToken);
            return site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        }) ?? "remittance";
    }

    private static SubscriptionDto Map(MaxioSubscription subscription, bool alreadySubscribed)
    {
        var priceInCents = subscription.ProductPriceInCents != 0
            ? subscription.ProductPriceInCents
            : subscription.Product?.PriceInCents ?? 0;

        DateTimeOffset? nextBillingAt = null;
        if (!string.IsNullOrWhiteSpace(subscription.CurrentPeriodEndsAt) &&
            DateTimeOffset.TryParse(subscription.CurrentPeriodEndsAt, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
        {
            nextBillingAt = parsed;
        }

        return new SubscriptionDto
        {
            SubscriptionId = subscription.Id,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name,
            Price = priceInCents / 100m,
            State = subscription.State ?? "unknown",
            NextBillingAt = nextBillingAt,
            CustomerId = subscription.Customer?.Id ?? 0,
            Reference = subscription.Reference ?? string.Empty,
            AlreadySubscribed = alreadySubscribed
        };
    }

    public static string CustomerReference(string userId) => $"eshoponweb:user:{userId}";

    public static string SubscriptionReference(string userId, string planHandle) =>
        $"eshoponweb:subscription:{userId}:{planHandle}";

    /// <summary>Derives a stable UUID-shaped uniqueness token from a logical operation id.</summary>
    public static string UniquenessToken(string operationId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(operationId));
        return new Guid(hash.AsSpan(0, 16)).ToString("D");
    }
}
