using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscription use cases. The billing system is the only store: nothing is persisted locally, so the
/// shopper's subscriptions survive restarts and database resets.
/// </summary>
/// <remarks>
/// Duplicate protection has two layers. <see cref="SubscriberLock"/> serializes requests inside one process.
/// Across processes, both the customer and the subscription are created with a predictable reference,
/// which the billing system refuses to accept twice.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private readonly IBillingGateway _billing;
    private readonly SubscriberLock _subscriberLock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, SubscriberLock subscriberLock, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscriberLock = subscriberLock;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customer == null)
        {
            // Reading must not create billing records.
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .Where(s => s.IsCatalogPlan)
            .OrderByDescending(s => s.CreatedAt)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        var plan = await _billing.FindPlanAsync(planHandle, cancellationToken)
            ?? throw new BillingException(BillingErrorKind.PlanNotFound, $"There is no subscription plan '{planHandle}'.");

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingErrorKind.Rejected,
                $"The plan '{plan.Handle}' requires a payment method, which cannot be captured here.");
        }

        using var _ = await _subscriberLock.AcquireAsync(subscriber.Reference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

        var live = subscriptions.FirstOrDefault(s => !s.HasEnded
            && string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));
        if (live != null)
        {
            return new SubscribeResult(live, Created: false);
        }

        var reference = NextReference(customer, plan, subscriptions);
        try
        {
            // Not tied to the caller's token: abandoning a write half way leaves its outcome unknown.
            var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, CancellationToken.None);
            _logger.LogInformation("Created subscription {SubscriptionId} for billing customer {CustomerId}", created.Id, customer.Id);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex.Kind is BillingErrorKind.Rejected or BillingErrorKind.Unavailable)
        {
            // Either another instance got there first, or the write succeeded and only the reply was lost.
            var existing = await TryFindSubscriptionAsync(reference);
            if (existing == null || existing.HasEnded)
            {
                throw;
            }

            _logger.LogWarning("Recovered subscription {SubscriptionId} after a failed create: {Reason}", existing.Id, ex.Message);
            return new SubscribeResult(existing, Created: ex.Kind == BillingErrorKind.Unavailable);
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customer != null)
        {
            return customer;
        }

        try
        {
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (BillingException ex) when (ex.Kind is BillingErrorKind.Rejected or BillingErrorKind.Unavailable)
        {
            // References are unique, so losing a race (or a lost reply) shows up here.
            customer = await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken);
            if (customer == null)
            {
                throw;
            }
            return customer;
        }
    }

    private async Task<CustomerSubscription?> TryFindSubscriptionAsync(string reference)
    {
        try
        {
            return await _billing.FindSubscriptionAsync(reference, CancellationToken.None);
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Could not check for an existing subscription: {Reason}", ex.Message);
            return null;
        }
    }

    // Concurrent requests see the same history and so pick the same reference. A shopper who
    // re-subscribes after cancelling gets the next number.
    private static string NextReference(BillingCustomer customer, SubscriptionPlan plan,
        IReadOnlyList<CustomerSubscription> subscriptions)
    {
        var used = subscriptions.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var number = 1;
        string reference;
        do
        {
            reference = $"eshop-{customer.Id}-{plan.Handle}-{number++}";
        }
        while (used.Contains(reference));

        return reference;
    }
}
