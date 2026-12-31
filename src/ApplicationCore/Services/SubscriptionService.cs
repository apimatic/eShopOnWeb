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
/// Subscription rules. A shopper has at most one live subscription per plan.
/// </summary>
/// <remarks>
/// Duplicates are prevented in two layers. A per-shopper lock serializes requests inside this process,
/// so a double-click finds the first request's subscription. Across processes, the billing system's
/// unique customer and subscription references let only one of two racing creates succeed.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxReferenceAttempts = 5;
    private const int MaxSettleChecks = 6;
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(500);

    // Striped so that memory stays bounded however many shoppers there are.
    private static readonly SemaphoreSlim[] Locks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billing;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        // Reading never creates a billing customer.
        var customer = await _billing.FindCustomerByReferenceAsync(subscriber.CustomerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    // Deliberately not cancellable: abandoning a signup midway because the caller disconnected would
    // leave its outcome unknown. The gateway's own timeout bounds each call.
    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle)
    {
        var plans = await _billing.ListPlansAsync();
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        // Signups are invoiced rather than charged, which the billing system would also accept for a
        // card-required plan. Enforce the merchant's requirement here.
        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        var gate = Locks[(uint)StringComparer.Ordinal.GetHashCode(subscriber.CustomerReference) % (uint)Locks.Length];
        await gate.WaitAsync();
        try
        {
            var customer = await EnsureCustomerAsync(subscriber);

            var forPlan = (await _billing.ListSubscriptionsAsync(customer.Id))
                .Where(s => string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var live = forPlan.FirstOrDefault(s => s.IsLive);
            if (live is not null)
            {
                live = await SettleAsync(live);
                if (live.IsLive)
                {
                    return new SubscribeResult(live, Created: false);
                }
            }

            return await CreateSubscriptionAsync(customer, plan, sequence: forPlan.Count + 1);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber)
    {
        var customer = await _billing.FindCustomerByReferenceAsync(subscriber.CustomerReference);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            customer = await _billing.CreateCustomerAsync(subscriber);
            _logger.LogInformation("Created billing customer {CustomerId}", customer.Id);
            return customer;
        }
        catch (BillingException ex) when (ex is BillingRequestRejectedException or BillingUnavailableException)
        {
            // Another process may have won the race, or the write landed but the response was lost.
            var existing = await _billing.FindCustomerByReferenceAsync(subscriber.CustomerReference);
            if (existing is null)
            {
                throw;
            }

            return existing;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan,
        int sequence)
    {
        // The reference is deterministic, so two processes racing to create the same subscription
        // collide. The sequence moves on once earlier subscriptions to the plan have ended.
        for (var attempt = 0; attempt < MaxReferenceAttempts; attempt++)
        {
            var reference = SubscriptionReference(customer.Reference, plan.Handle, sequence + attempt);
            try
            {
                var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference);
                _logger.LogInformation("Created subscription {SubscriptionId} for billing customer {CustomerId}",
                    created.Id, customer.Id);
                return new SubscribeResult(await SettleAsync(created), Created: true);
            }
            catch (BillingException ex) when (ex is BillingRequestRejectedException or BillingUnavailableException)
            {
                var holder = await _billing.FindSubscriptionByReferenceAsync(reference);
                if (holder is null)
                {
                    // Nothing was created: a genuine rejection or outage.
                    throw;
                }

                // The winner of a race may still be creating it.
                holder = await SettleAsync(holder);

                if (holder.CustomerId == customer.Id && holder.IsLive &&
                    string.Equals(holder.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("Reconciled subscription {SubscriptionId} after a failed create", holder.Id);
                    // A lost response means this request created it; a rejection means another one did.
                    return new SubscribeResult(holder, Created: ex is BillingUnavailableException);
                }

                // The reference belongs to an ended or since-changed subscription. Try the next one.
            }
        }

        throw new SubscriptionConflictException();
    }

    private async Task<CustomerSubscription> SettleAsync(CustomerSubscription subscription)
    {
        for (var check = 0; check < MaxSettleChecks && subscription is { IsPending: true, Reference: not null }; check++)
        {
            await Task.Delay(SettleDelay);
            try
            {
                subscription = await _billing.FindSubscriptionByReferenceAsync(subscription.Reference) ?? subscription;
            }
            catch (BillingException)
            {
                // Only refreshing what is already known: never turn a successful signup into an error.
                break;
            }
        }

        return subscription;
    }

    internal static string SubscriptionReference(string customerReference, string planHandle, int sequence)
    {
        var reference = $"{customerReference}:{planHandle}:{sequence}";
        return reference.Length <= Subscriber.MaxReferenceLength
            ? reference
            : $"{Subscriber.ReferencePrefix}sha256:{Subscriber.Hash($"{customerReference}:{planHandle}")}:{sequence}";
    }
}
