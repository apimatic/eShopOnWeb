using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Orchestrates subscription enrollment in Maxio. Maxio remains the billing system of
/// record: every plan, customer and subscription is read from and written to Maxio, and
/// deterministic Maxio references make the subscribe operation idempotent.
/// </summary>
internal sealed class SubscriptionService : ISubscriptionService
{
    private const string InvoiceCollectionMethod = "invoice";

    private readonly MaxioApiClient _maxio;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioApiClient maxio,
        IOptions<MaxioSettings> settings,
        ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct = default)
    {
        var family = await _maxio.GetProductFamilyByHandleAsync(_settings.ProductFamilyHandle, ct).ConfigureAwait(false);
        if (family is null)
        {
            throw new MaxioCatalogException($"The Maxio product family '{_settings.ProductFamilyHandle}' was not found.");
        }

        var products = await _maxio.ListProductsByFamilyAsync(family.Id, ct).ConfigureAwait(false);

        return products
            .Where(p => string.IsNullOrEmpty(p.ArchivedAt))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new SubscriptionPlanDto
            {
                Handle = p.Handle,
                Name = p.Name,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Price = p.PriceInCents / 100m,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit
            })
            .ToList();
    }

    public async Task<SubscriptionCreationResult> SubscribeAsync(
        string userName,
        string email,
        string planHandle,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A signed-in user is required.", nameof(userName));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var plans = await ListPlansAsync(ct).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(planHandle);
        }

        var customerReference = CustomerReference(userName);
        var customer = await EnsureCustomerAsync(customerReference, email, ct).ConfigureAwait(false);

        var subscriptionReference = SubscriptionReference(userName, plan.Handle);
        var existing = await _maxio.LookupSubscriptionByReferenceAsync(subscriptionReference, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            _logger.LogInformation("Reused Maxio subscription {SubscriptionId} for plan {PlanHandle}", existing.Id, plan.Handle);
            return new SubscriptionCreationResult(MapSubscription(existing), Created: false);
        }

        try
        {
            var created = await _maxio.CreateSubscriptionAsync(
                new CreateMaxioSubscriptionRequest
                {
                    Subscription = new CreateMaxioSubscriptionFields
                    {
                        CustomerId = customer.Id,
                        ProductHandle = plan.Handle,
                        Reference = subscriptionReference,
                        PaymentCollectionMethod = InvoiceCollectionMethod
                    }
                },
                ct).ConfigureAwait(false);

            _logger.LogInformation("Created Maxio subscription {SubscriptionId} for plan {PlanHandle}", created.Id, plan.Handle);
            return new SubscriptionCreationResult(MapSubscription(created), Created: true);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateReference)
        {
            // A concurrent double-click can win the race between lookup and create.
            // Maxio's unique reference prevents the second subscription; read the winner.
            var raced = await _maxio.LookupSubscriptionByReferenceAsync(subscriptionReference, ct).ConfigureAwait(false);
            if (raced is not null)
            {
                _logger.LogInformation("Reused Maxio subscription {SubscriptionId} after a duplicate-reference race", raced.Id);
                return new SubscriptionCreationResult(MapSubscription(raced), Created: false);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct = default)
    {
        var customer = await _maxio.LookupCustomerByReferenceAsync(CustomerReference(userName), ct).ConfigureAwait(false);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListSubscriptionsByCustomerAsync(customer.Id, ct).ConfigureAwait(false);

        return subscriptions
            .Select(MapSubscription)
            .OrderByDescending(s => s.CreatedAt)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var existing = await _maxio.LookupCustomerByReferenceAsync(reference, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            _logger.LogInformation("Reused Maxio customer {CustomerId}", existing.Id);
            return existing;
        }

        try
        {
            var created = await _maxio.CreateCustomerAsync(
                new CreateMaxioCustomerRequest
                {
                    Customer = new CreateMaxioCustomerFields
                    {
                        FirstName = FirstName(email),
                        LastName = "Shopper",
                        Email = email,
                        Reference = reference
                    }
                },
                ct).ConfigureAwait(false);

            _logger.LogInformation("Created Maxio customer {CustomerId}", created.Id);
            return created;
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateReference)
        {
            // Same race as subscriptions: another request created the customer first.
            var raced = await _maxio.LookupCustomerByReferenceAsync(reference, ct).ConfigureAwait(false);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference ?? string.Empty,
            State = subscription.State,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval ?? 0,
            IntervalUnit = subscription.Product?.IntervalUnit ?? string.Empty,
            NextBillingDate = ParseDate(subscription.CurrentPeriodEndsAt),
            CreatedAt = ParseDate(subscription.CreatedAt),
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }

    private static DateTimeOffset? ParseDate(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    private static string FirstName(string email)
    {
        var localPart = email.Split('@')[0];
        return string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;
    }

    // Hashing keeps the identifier stable, opaque and valid regardless of characters in
    // the Identity user name (which is an email address in eShopOnWeb).
    private static string CustomerReference(string userName)
        => $"eshop-user-{StableHash(userName)}";

    private static string SubscriptionReference(string userName, string planHandle)
        => $"eshop-subscription-{StableHash(userName)}-{planHandle.ToLowerInvariant()}";

    private static string StableHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim().ToLowerInvariant()));
        return Convert.ToHexString(bytes).Substring(0, 16).ToLowerInvariant();
    }
}
