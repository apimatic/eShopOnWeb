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
/// Subscribes shop accounts to plans without ever creating a second customer, or a second live
/// subscription to the same plan.
/// </summary>
/// <remarks>
/// Nothing is stored locally: the billing system is the record. Two safeguards cover repeated
/// requests. Within a process, <see cref="SubscriberLocks"/> serializes attempts per subscriber.
/// Across processes, customers and subscriptions are created with deterministic references that the
/// billing system keeps unique, so the loser of a race finds the winner's record instead.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxReferenceAttempts = 5;

    private readonly IBillingGateway _billing;
    private readonly SubscriberLocks _locks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, SubscriberLocks locks,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _locks = locks;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken)
    {
        // Only plans from the configured catalog can be bought, whatever else the billing site sells.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))
                   ?? throw new SubscriptionPlanNotFoundException(planHandle);

        using var subscriberLock = await _locks.AcquireAsync(subscriber.Reference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var onThisPlan = subscriptions.Where(s => s.PlanHandle == plan.Handle).ToList();

        var current = onThisPlan.Where(s => s.IsLive).OrderByDescending(s => s.CreatedAt).FirstOrDefault();
        if (current is not null)
        {
            return new SubscribeResult(current, AlreadySubscribed: true);
        }

        // The shop captures no payment details. Invoicing would get past this, but the merchant asked
        // for a payment method on this plan, so it is not sold here.
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException(new[]
            {
                $"Plan '{plan.Handle}' requires a payment method, which this shop cannot collect yet."
            });
        }

        // Ended subscriptions keep their reference, so each re-subscribe takes the next number.
        var generation = onThisPlan.Count + 1;
        for (var attempt = 0; attempt < MaxReferenceAttempts; attempt++, generation++)
        {
            var reference = $"{subscriber.Reference}:{plan.Handle}:{generation}";
            try
            {
                // Not cancellable: a caller hanging up must not leave the outcome of a write unknown.
                var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference,
                    CancellationToken.None);
                _logger.LogInformation("Created billing subscription {0} on plan {1}.", created.Id, plan.Handle);
                return new SubscribeResult(created, AlreadySubscribed: false);
            }
            catch (BillingDuplicateReferenceException)
            {
                var holder = await FindLiveAsync(reference, customer, plan);
                if (holder is not null)
                {
                    return new SubscribeResult(holder, AlreadySubscribed: true);
                }
            }
            catch (BillingUnavailableException ex) when (ex.OutcomeUnknown)
            {
                // A timeout or server error does not mean the write failed: look before reporting it.
                _logger.LogWarning("Outcome of subscribing to plan {0} is unknown; reconciling.", plan.Handle);
                var holder = await FindLiveAsync(reference, customer, plan);
                if (holder is not null)
                {
                    return new SubscribeResult(holder, AlreadySubscribed: false);
                }

                throw;
            }
        }

        throw new BillingUnavailableException("Could not allocate a subscription reference. Please try again.");
    }

    private async Task<CustomerSubscription?> FindLiveAsync(string reference, BillingCustomer customer,
        SubscriptionPlan plan)
    {
        var found = await _billing.FindSubscriptionByReferenceAsync(reference, CancellationToken.None);

        return found is { IsLive: true } && found.CustomerId == customer.Id && found.PlanHandle == plan.Handle
            ? found
            : null;
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        var existing = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (BillingException ex) when (ex is BillingDuplicateReferenceException
                                          or BillingUnavailableException { OutcomeUnknown: true })
        {
            // Either someone else created it first, or our own request got through unanswered.
            var found = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, CancellationToken.None);
            if (found is not null)
            {
                return found;
            }

            throw;
        }
    }
}
