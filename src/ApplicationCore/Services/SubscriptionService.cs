using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Enrolls shoppers in subscription plans. Subscribing is idempotent per shopper and plan:
/// <list type="bullet">
/// <item>within this process, requests for one shopper are serialized;</item>
/// <item>across processes, the billing system refuses a duplicate customer or subscription reference,
/// and both are derived deterministically from the shopper.</item>
/// </list>
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxReferenceAttempts = 5;

    // A fixed set of locks: bounded memory, at the cost of two shoppers occasionally sharing one.
    private static readonly SemaphoreSlim[] SubscriberLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billing;

    public SubscriptionService(IBillingGateway billing)
    {
        _billing = billing;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string subscriberReference,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(subscriberReference, nameof(subscriberReference));

        var customer = await _billing.FindCustomerAsync(subscriberReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // Only plans in the configured catalog can be subscribed to.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var subscriberLock = SubscriberLocks[(uint)subscriber.Reference.GetHashCode() % SubscriberLocks.Length];
        await subscriberLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
            return await EnsureSubscriptionAsync(customer, subscriber, plan, cancellationToken);
        }
        finally
        {
            subscriberLock.Release();
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            // Writes are not abandoned when the caller disconnects: a half-finished write
            // would release the lock before its outcome is visible.
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (BillingException ex) when (ex.Kind is BillingErrorKind.Rejected or BillingErrorKind.Unavailable)
        {
            // Another instance may have created it, or our request succeeded without a response.
            customer = await _billing.FindCustomerAsync(subscriber.Reference, CancellationToken.None);
            if (customer is null)
            {
                throw;
            }

            return customer;
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(BillingCustomer customer, Subscriber subscriber,
        SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var existing = subscriptions.FirstOrDefault(s => s.IsOngoing && s.PlanHandle == plan.Handle);
        if (existing is not null)
        {
            return new SubscribeResult(existing, Created: false);
        }

        // References stay reserved after cancellation, so each new enrollment takes the next sequence number.
        var prefix = $"{subscriber.Reference}|{plan.Handle}|";
        var sequence = subscriptions.Count(s => s.Reference?.StartsWith(prefix, StringComparison.Ordinal) == true);

        for (var attempt = 1; ; attempt++, sequence++)
        {
            var reference = prefix + sequence;
            try
            {
                var created = await _billing.CreateSubscriptionAsync(customer.Id, plan, reference, CancellationToken.None);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingException ex) when (ex.Kind is BillingErrorKind.Rejected or BillingErrorKind.Unavailable)
            {
                var holder = await _billing.FindSubscriptionAsync(reference, CancellationToken.None);
                if (holder is null || holder.CustomerId != customer.Id)
                {
                    throw;
                }

                if (holder.IsOngoing)
                {
                    // Rejected: someone else made it. Unavailable: most likely we made it and lost the
                    // response, though Maxio can also answer 500 to the loser of a simultaneous create.
                    return new SubscribeResult(holder, Created: ex.Kind == BillingErrorKind.Unavailable);
                }

                if (attempt >= MaxReferenceAttempts)
                {
                    throw;
                }
            }
        }
    }
}
