using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Maxio.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Maxio;

/// <summary>
/// Orchestrates the eShopOnWeb ↔ Maxio subscription flow on top of <see cref="IMaxioClient"/>:
///
///   * Plans   — lists the non-archived products of the configured Maxio product family
///               (short-lived in-memory cache; the spec offers no family filter on
///               GET /products.json, so filtering happens here).
///   * Subscribe — ensures a Maxio customer exists for the eShopOnWeb user (idempotent via
///               the unique customer reference), then enrolls them in a plan. Re-subscribing
///               to a plan that already has a live subscription returns the existing
///               subscription instead of creating a duplicate, so a double-click can never
///               create two customers or two subscriptions.
///   * Mine    — lists the subscriptions of the caller's Maxio customer (empty when the
///               caller has never subscribed).
/// </summary>
public sealed class MaxioSubscriptionService
{
    private const string PlansCacheKey = "maxio:subscription-plans";
    private static readonly TimeSpan PlansCacheDuration = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Per-(shopper, plan) in-process gates that serialize concurrent subscribe calls,
    /// closing the check-then-create race window on double-clicks.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> EnrollmentLocks = new();

    private readonly SemaphoreSlim _plansLock = new(1, 1);
    private readonly IMaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioClient client,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Subscription states after which a shopper may subscribe to the same plan again.</summary>
    private static readonly HashSet<string> TerminatedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended",
    };

    /// <summary>
    /// Lists the subscribable plans (Maxio products) of the configured product family,
    /// cheapest first.
    /// </summary>
    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(PlansCacheKey, out IReadOnlyList<SubscriptionPlan>? cached) && cached is not null)
        {
            return cached;
        }

        await _plansLock.WaitAsync(cancellationToken);
        try
        {
            if (_cache.TryGetValue(PlansCacheKey, out cached) && cached is not null)
            {
                return cached;
            }

            var familyHandle = RequireFamilyHandle();
            var products = await _client.ListProductsAsync(cancellationToken);

            var plans = products
                .Where(product =>
                    product.ArchivedAt is null &&
                    !string.IsNullOrWhiteSpace(product.Handle) &&
                    string.Equals(product.ProductFamily?.Handle, familyHandle, StringComparison.OrdinalIgnoreCase))
                .Select(SubscriptionPlan.FromProduct)
                .OrderBy(plan => plan.PriceInCents)
                .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            _cache.Set(PlansCacheKey, plans, PlansCacheDuration);

            _logger.LogInformation("Loaded {Count} subscription plan(s) from Maxio product family '{Family}'.",
                plans.Count, familyHandle);

            return plans;
        }
        finally
        {
            _plansLock.Release();
        }
    }

    /// <summary>
    /// Ensures a Maxio customer exists for the shopper, then subscribes them to the plan
    /// with the given product handle. Idempotent: when the shopper already has a live
    /// subscription to that plan, the existing subscription is returned unchanged.
    /// </summary>
    public async Task<SubscribeResult> SubscribeAsync(ShopperIdentity shopper, string productHandle, CancellationToken cancellationToken = default)
    {
        if (shopper is null)
        {
            throw new ArgumentNullException(nameof(shopper));
        }

        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("Product handle must not be empty.", nameof(productHandle));
        }

        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(candidate =>
                       string.Equals(candidate.Handle, productHandle, StringComparison.OrdinalIgnoreCase))
                   ?? throw new SubscriptionPlanNotFoundException(productHandle);

        var gate = EnrollmentLocks.GetOrAdd($"{shopper.UserId}|{plan.Handle}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(shopper, cancellationToken);

            var existing = (await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken))
                .Where(subscription =>
                    !IsTerminated(subscription) &&
                    string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(subscription => subscription.Id)
                .FirstOrDefault();

            if (existing is not null)
            {
                _logger.LogInformation(
                    "Shopper {ShopperId} already holds subscription {SubscriptionId} (state {State}) for plan '{Plan}'; returning it without creating a duplicate.",
                    shopper.UserId, existing.Id, existing.State, plan.Handle);
                return new SubscribeResult(existing, AlreadyExisted: true);
            }

            var request = new CreateMaxioSubscriptionRequest
            {
                ProductHandle = plan.Handle,
                CustomerReference = string.IsNullOrWhiteSpace(customer.Reference) ? shopper.CustomerReference : customer.Reference,
                Reference = $"eshop-sub-{shopper.UserId}-{plan.Handle}",
                ReceivesInvoiceEmails = "true",
            };

            MaxioSubscription subscription;
            try
            {
                subscription = await _client.CreateSubscriptionAsync(request, cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.UnprocessableEntity &&
                                               ex.Errors.Any(error => error.Contains("payment method", StringComparison.OrdinalIgnoreCase)))
            {
                // The Maxio site refuses to capture the initial balance without a payment
                // method on file. The eShop plans are configured with no payment method
                // required at signup, so defer the first billing to the start of the next
                // period (spec: Create-Subscription.yaml, next_billing_at) rather than
                // demanding card capture / 3-D Secure.
                request.NextBillingAt = ComputeFirstBillingDate(plan);
                _logger.LogInformation(
                    "Maxio requires a payment method for the initial balance of plan '{Plan}'; deferring first billing to {NextBillingAt}.",
                    plan.Handle, request.NextBillingAt);
                subscription = await _client.CreateSubscriptionAsync(request, cancellationToken);
            }

            _logger.LogInformation(
                "Shopper {ShopperId} subscribed to plan '{Plan}' (Maxio subscription {SubscriptionId}, state {State}).",
                shopper.UserId, plan.Handle, subscription.Id, subscription.State);

            return new SubscribeResult(subscription, AlreadyExisted: false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Lists the caller's Maxio subscriptions. Returns an empty list when the shopper
    /// has no Maxio customer yet (i.e. has never subscribed).
    /// </summary>
    public async Task<IReadOnlyList<MaxioSubscription>> GetMySubscriptionsAsync(ShopperIdentity shopper, CancellationToken cancellationToken = default)
    {
        if (shopper is null)
        {
            throw new ArgumentNullException(nameof(shopper));
        }

        var customer = await _client.FindCustomerByReferenceAsync(shopper.CustomerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    /// <summary>
    /// Idempotently ensures a Maxio customer exists for the shopper.
    /// Lookup-first by the deterministic reference; on a create race (Maxio enforces
    /// reference uniqueness with a 422), the concurrently created customer is fetched.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(ShopperIdentity shopper, CancellationToken cancellationToken)
    {
        var existing = await _client.FindCustomerByReferenceAsync(shopper.CustomerReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _client.CreateCustomerAsync(new CreateMaxioCustomerRequest
            {
                FirstName = shopper.FirstName,
                LastName = shopper.LastName,
                Email = shopper.Email,
                Reference = shopper.CustomerReference,
            }, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.UnprocessableEntity)
        {
            // Most likely a concurrent create won the reference-uniqueness race; re-lookup.
            var raced = await _client.FindCustomerByReferenceAsync(shopper.CustomerReference, cancellationToken);
            if (raced is not null)
            {
                _logger.LogInformation(
                    "Maxio customer for shopper {ShopperId} was created concurrently; reusing customer {CustomerId}.",
                    shopper.UserId, raced.Id);
                return raced;
            }

            throw;
        }
    }

    private string RequireFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio is not configured: set Maxio:ProductFamilyHandle (environment variable MAXIO_DEFAULT_PRODUCT_FAMILY) " +
                "to the handle of the product family that contains the subscribable plans.");
        }

        return _options.ProductFamilyHandle;
    }

    private static bool IsTerminated(MaxioSubscription subscription) =>
        subscription.State is not null && TerminatedStates.Contains(subscription.State);

    /// <summary>
    /// Computes the first billing date for a plan when signup must not capture payment:
    /// one full interval (per the product's price point) in the future.
    /// </summary>
    private static DateTimeOffset ComputeFirstBillingDate(SubscriptionPlan plan)
    {
        var interval = plan.Interval > 0 ? plan.Interval : 1;
        var now = DateTimeOffset.UtcNow;

        return string.Equals(plan.IntervalUnit, "day", StringComparison.OrdinalIgnoreCase)
            ? now.AddDays(interval).AddMinutes(5)
            : now.AddMonths(interval).AddMinutes(5);
    }
}