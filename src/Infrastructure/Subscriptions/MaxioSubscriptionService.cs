using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Subscriptions;

/// <summary>
/// Implements the application's recurring-subscription use cases against Maxio
/// Advanced Billing. Maxio is the system of record: the eShopOnWeb user id is
/// stored as the Maxio customer reference, so the customer/subscription mapping
/// survives application restarts without a local database.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private static readonly TimeSpan CatalogCacheDuration = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, CatalogCacheEntry> CatalogCache = new();
    private static readonly SemaphoreSlim[] UserLocks = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();

    private static readonly HashSet<string> EndOfLifeStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create"
    };

    private readonly IMaxioClient _maxioClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioClient maxioClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _maxioClient = maxioClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();
        var cacheKey = $"{_options.Subdomain}|{_options.BaseUrl}|{familyHandle}";

        if (CatalogCache.TryGetValue(cacheKey, out var cached) &&
            cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            return cached.Plans;
        }

        IReadOnlyList<MaxioProduct> products;
        try
        {
            products = await _maxioClient.ListProductsForFamilyAsync(familyHandle, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingConfigurationException(
                $"The Maxio product family '{familyHandle}' was not found on the configured site.", ex);
        }

        var plans = products
            .Where(p => !string.IsNullOrWhiteSpace(p.Handle))
            // This flow enrolls customers without capturing a card. Only
            // expose plans that Maxio will let us create without a payment
            // profile; a card-required plan would fail at subscribe time.
            .Where(p => !p.RequireCreditCard)
            .Select(p => MapPlan(p, familyHandle))
            .OrderByDescending(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        CatalogCache[cacheKey] = new CatalogCacheEntry(DateTimeOffset.UtcNow.Add(CatalogCacheDuration), plans);
        return plans;
    }

    public async Task<SubscriptionEnrollment> SubscribeAsync(
        SubscriptionUser user,
        string? planHandle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (string.IsNullOrWhiteSpace(user.Id))
        {
            throw new ArgumentException("The subscription user must have an id.", nameof(user));
        }

        var plans = await GetAvailablePlansAsync(cancellationToken).ConfigureAwait(false);
        if (plans.Count == 0)
        {
            throw new BillingConfigurationException(
                $"No subscription plans are available in the Maxio product family '{RequireProductFamilyHandle()}'.");
        }

        var plan = SelectPlan(plans, planHandle);

        // Serialize subscribe attempts per user inside this process. Together
        // with the deterministic customer reference and live-subscription
        // check, this prevents double-clicks from creating duplicate customers
        // or subscriptions.
        using (await AcquireUserLockAsync(user.Id, cancellationToken).ConfigureAwait(false))
        {
            var customer = await EnsureCustomerAsync(user, cancellationToken).ConfigureAwait(false);
            var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);

            var existing = subscriptions.FirstOrDefault(s => IsSamePlan(s, plan) && !EndOfLifeStates.Contains(s.State));
            if (existing is not null)
            {
                _logger.LogInformation(
                    "User {UserId} is already subscribed to plan {PlanHandle} (subscription {SubscriptionId}).",
                    user.Id,
                    plan.Handle,
                    existing.Id);

                return new SubscriptionEnrollment(MapSubscription(existing), WasCreated: false);
            }

            var baseReference = BuildSubscriptionReference(user.Id, plan.Handle);
            var reference = baseReference;
            if (subscriptions.Any(s => string.Equals(s.Reference, baseReference, StringComparison.OrdinalIgnoreCase)))
            {
                // A previous subscription with the deterministic reference is
                // in an end-of-life state. Keep references unique while still
                // making the first subscription attempt idempotent.
                reference = $"{baseReference}-{Guid.NewGuid():N}";
            }

            var newSubscription = new MaxioNewSubscription
            {
                CustomerId = customer.Id,
                ProductHandle = plan.Handle,
                Reference = reference,
                // No payment profile is collected by this flow. Remittance
                // billing lets Maxio create the subscription and issue an
                // invoice instead of attempting an immediate card charge.
                PaymentCollectionMethod = "remittance"
            };

            MaxioSubscription created;
            try
            {
                created = await _maxioClient.CreateSubscriptionAsync(newSubscription, cancellationToken).ConfigureAwait(false);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // A concurrent request (possibly on another app instance) may
                // have created the subscription first. If the deterministic
                // reference already resolves, treat this as a successful
                // idempotent replay rather than surfacing a duplicate error.
                var raced = await _maxioClient.FindSubscriptionByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
                if (raced is not null)
                {
                    return new SubscriptionEnrollment(MapSubscription(raced), WasCreated: false);
                }

                throw;
            }

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for user {UserId} on plan {PlanHandle}.",
                created.Id,
                user.Id,
                plan.Handle);

            return new SubscriptionEnrollment(MapSubscription(created), WasCreated: true);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> GetCustomerSubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Array.Empty<CustomerSubscription>();
        }

        var customer = await _maxioClient.FindCustomerByReferenceAsync(userId, cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        return subscriptions
            .Select(MapSubscription)
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriptionUser user, CancellationToken cancellationToken)
    {
        var existing = await _maxioClient.FindCustomerByReferenceAsync(user.Id, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = BuildCustomerName(user);
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        var newCustomer = new MaxioNewCustomer
        {
            FirstName = firstName,
            LastName = lastName,
            Email = email,
            Reference = user.Id
        };

        try
        {
            var created = await _maxioClient.CreateCustomerAsync(newCustomer, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Created Maxio customer {CustomerId} for eShopOnWeb user {UserId}.", created.Id, user.Id);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // The customer reference is unique in Maxio. If another request
            // created it between our lookup and create, use that customer.
            var raced = await _maxioClient.FindCustomerByReferenceAsync(user.Id, cancellationToken).ConfigureAwait(false);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private string RequireProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new BillingConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        return _options.ProductFamilyHandle;
    }

    private static SubscriptionPlan SelectPlan(IReadOnlyList<SubscriptionPlan> plans, string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            // Plans are ordered most expensive first, making the flagship plan
            // the deterministic default while remaining catalog-agnostic.
            return plans[0];
        }

        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        return plan ?? throw new SubscriptionPlanNotFoundException(planHandle);
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product, string familyHandle)
    {
        return new SubscriptionPlan(
            product.Id,
            product.Handle!,
            product.Name,
            product.Description,
            product.PriceInCents,
            product.Interval,
            product.IntervalUnit ?? "month",
            product.TrialPriceInCents,
            product.TrialInterval,
            product.TrialIntervalUnit,
            product.RequireCreditCard,
            product.ProductFamily?.Handle ?? familyHandle);
    }

    private static CustomerSubscription MapSubscription(MaxioSubscription subscription)
    {
        return new CustomerSubscription(
            subscription.Id,
            subscription.Reference,
            subscription.State,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.CurrentPeriodStartedAt,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.ActivatedAt,
            subscription.CreatedAt);
    }

    private static bool IsSamePlan(MaxioSubscription subscription, SubscriptionPlan plan)
    {
        if (subscription.Product is null)
        {
            return false;
        }

        return subscription.Product.Id == plan.ProductId ||
               string.Equals(subscription.Product.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildSubscriptionReference(string userId, string planHandle)
    {
        return $"eshop-{userId}-{planHandle}";
    }

    private static (string FirstName, string LastName) BuildCustomerName(SubscriptionUser user)
    {
        var source = !string.IsNullOrWhiteSpace(user.Email) ? user.Email : user.UserName;
        var localPart = source.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);

        var firstName = parts.Length > 0 ? Capitalize(parts[0]) : "Customer";
        var lastName = parts.Length > 1 ? Capitalize(parts[^1]) : "Subscriber";
        return (firstName, lastName);
    }

    private static string Capitalize(string value)
    {
        return string.IsNullOrEmpty(value)
            ? value
            : char.ToUpperInvariant(value[0]) + value[1..];
    }

    private static async Task<IDisposable> AcquireUserLockAsync(string userId, CancellationToken cancellationToken)
    {
        var index = (uint)StringComparer.Ordinal.GetHashCode(userId) % (uint)UserLocks.Length;
        var semaphore = UserLocks[index];
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new SemaphoreReleaser(semaphore);
    }

    private sealed record CatalogCacheEntry(DateTimeOffset ExpiresAtUtc, IReadOnlyList<SubscriptionPlan> Plans);

    private sealed class SemaphoreReleaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;

        public SemaphoreReleaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            _semaphore.Release();
        }
    }
}
