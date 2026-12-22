using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> implementation backed by Maxio Advanced
/// Billing as the system of record.
/// </summary>
/// <remarks>
/// Idempotency strategy: every Maxio entity created for an eShopOnWeb shopper carries a
/// deterministic <c>reference</c> derived from the shopper's user name (and, for
/// subscriptions, the plan handle). Lookups by reference happen before every create, and
/// creates are guarded by an in-process per-reference lock, so a double-click can never
/// produce duplicate customers or subscriptions. The mapping from eShopOnWeb user to
/// Maxio customer lives in Maxio itself (via the reference), so it survives local
/// database restarts. The user name is used as the key (rather than the store user id)
/// because it is the stable identity carried by the JWT and, unlike a generated id, it
/// survives identity-store restarts (e.g. the in-memory provider used in development).
/// </remarks>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const string ReferencePrefix = "eshoponweb";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CreateLocks = new();

    private readonly MaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioClient client,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = await ResolveProductFamilyAsync(cancellationToken);
        var products = await _client.GetFamilyProductsAsync(family.Id, cancellationToken);

        return products
            .Where(p => p.ArchivedAt is null)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<(SubscriptionDetails Subscription, bool WasCreated)> SubscribeAsync(
        ShopperIdentity shopper,
        string productHandle,
        CancellationToken cancellationToken = default)
    {
        if (shopper is null) throw new ArgumentNullException(nameof(shopper));
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(productHandle));
        }

        productHandle = productHandle.Trim();

        // Only plans from the configured product family may be subscribed to.
        var plan = (await GetPlansAsync(cancellationToken))
            .FirstOrDefault(p => string.Equals(p.Handle, productHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new KeyNotFoundException(
                $"Plan '{productHandle}' was not found in product family '{_options.ProductFamilyHandle}'.");
        }

        var customer = await EnsureCustomerAsync(shopper, cancellationToken);

        var subscriptionReference = SubscriptionReference(shopper, plan.Handle);
        var existing = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Shopper {UserId} already has subscription {SubscriptionId} for plan {PlanHandle}; returning existing.",
                shopper.UserId, existing.Id, plan.Handle);
            return (MapSubscription(existing), false);
        }

        var lockKey = $"subscription:{subscriptionReference}";
        var gate = CreateLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Re-check under the lock: a concurrent request may have created it meanwhile.
            existing = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                return (MapSubscription(existing), false);
            }

            var request = new MaxioCreateSubscriptionRequest
            {
                Subscription = new MaxioSubscriptionCreatePayload
                {
                    CustomerId = customer.Id,
                    ProductHandle = plan.Handle!,
                    Reference = subscriptionReference,
                    // This enrollment flow never captures a payment profile, so the
                    // subscription is created with invoice (remittance) collection:
                    // Maxio refuses automatic collection when a signup balance is due
                    // and no payment method is on file. The seeded plans are configured
                    // with "payment method not required", which pairs with remittance.
                    PaymentCollectionMethod = "remittance",
                },
            };

            var subscription = await _client.CreateSubscriptionAsync(request, cancellationToken);
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} (state {State}) for shopper {UserId} on plan {PlanHandle}.",
                subscription.Id, subscription.State, shopper.UserId, plan.Handle);
            return (MapSubscription(subscription), true);
        }
        finally
        {
            gate.Release();
            // Avoid unbounded growth of the lock table for a long-lived process.
            if (gate.CurrentCount == 1)
            {
                CreateLocks.TryRemove(lockKey, out _);
            }
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(
        ShopperIdentity shopper,
        CancellationToken cancellationToken = default)
    {
        if (shopper is null) throw new ArgumentNullException(nameof(shopper));

        var customer = await _client.FindCustomerByReferenceAsync(CustomerReference(shopper), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _client.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(MapSubscription).ToList();
    }

    private async Task<MaxioProductFamily> ResolveProductFamilyAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                $"Maxio integration is not configured: set '{MaxioOptions.SectionName}:ProductFamilyHandle'.");
        }

        var families = await _client.GetProductFamiliesAsync(cancellationToken);
        var family = families.FirstOrDefault(f =>
            string.Equals(f.Handle, _options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase) && f.ArchivedAt is null);

        if (family is null)
        {
            throw new InvalidOperationException(
                $"Product family with handle '{_options.ProductFamilyHandle}' was not found (or is archived) on the configured Maxio site.");
        }

        return family;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ShopperIdentity shopper, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(shopper);

        var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var lockKey = $"customer:{reference}";
        var gate = CreateLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            var request = new MaxioCreateCustomerRequest
            {
                Customer = new MaxioCustomerCreatePayload
                {
                    FirstName = shopper.FirstName,
                    LastName = shopper.LastName,
                    Email = shopper.Email,
                    Reference = reference,
                },
            };

            var customer = await _client.CreateCustomerAsync(request, cancellationToken);
            _logger.LogInformation(
                "Created Maxio customer {CustomerId} for eShopOnWeb user {UserId}.",
                customer.Id, shopper.UserId);
            return customer;
        }
        finally
        {
            gate.Release();
            if (gate.CurrentCount == 1)
            {
                CreateLocks.TryRemove(lockKey, out _);
            }
        }
    }

    private static string CustomerReference(ShopperIdentity shopper) =>
        $"{ReferencePrefix}:customer:{shopper.UserName}";

    private static string SubscriptionReference(ShopperIdentity shopper, string productHandle) =>
        $"{ReferencePrefix}:sub:{shopper.UserName}:{productHandle}";

    private static SubscriptionPlan MapPlan(MaxioProduct product) => new(
        Handle: product.Handle ?? string.Empty,
        Name: product.Name ?? string.Empty,
        Description: product.Description,
        PriceInCents: product.PriceInCents,
        Interval: product.Interval,
        IntervalUnit: product.IntervalUnit ?? string.Empty,
        InitialChargeInCents: product.InitialChargeInCents,
        TrialPriceInCents: product.TrialPriceInCents,
        TrialInterval: product.TrialInterval,
        TrialIntervalUnit: product.TrialIntervalUnit,
        // require_credit_card is the authoritative flag; request_credit_card is
        // deprecated per the Maxio spec ("can be ignored unless you have legacy
        // hosted pages") and is intentionally not considered here.
        RequireCreditCard: product.RequireCreditCard == true,
        Taxable: product.Taxable);

    private static SubscriptionDetails MapSubscription(MaxioSubscription subscription) => new(
        Id: subscription.Id,
        State: subscription.State ?? string.Empty,
        ProductHandle: subscription.Product?.Handle,
        ProductName: subscription.Product?.Name,
        ProductPriceInCents: subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        Interval: subscription.Product?.Interval,
        IntervalUnit: subscription.Product?.IntervalUnit,
        NextAssessmentAt: subscription.NextAssessmentAt,
        CurrentPeriodStartedAt: subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt: subscription.CurrentPeriodEndsAt,
        ActivatedAt: subscription.ActivatedAt,
        ExpiresAt: subscription.ExpiresAt,
        CreatedAt: subscription.CreatedAt,
        CustomerId: subscription.Customer?.Id);
}