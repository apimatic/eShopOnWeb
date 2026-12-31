using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscription use cases. The billing system is the system of record: nothing is stored locally,
/// so every decision is made from what billing currently holds.
/// </summary>
/// <remarks>
/// Duplicate enrolment is prevented in two layers. A per-subscriber lock serializes requests in this
/// process, and each subscription gets a deterministic reference, which billing keeps unique, so
/// that concurrent requests on different instances cannot both succeed.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxReferenceAttempts = 3;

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
        // Reading never creates a customer.
        var customer = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.IsLive).ThenByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        using var subscriberLock = await _subscriberLock.AcquireAsync(subscriber.Reference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

        var existing = FindLive(subscriptions, plan.Handle);
        if (existing is not null)
        {
            return new SubscribeResult(existing, Created: false);
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException(
                $"Plan '{plan.Handle}' requires a payment method, which cannot be collected here.");
        }

        return await CreateSubscriptionAsync(subscriber, customer, plan.Handle, subscriptions);
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            // Writes are not tied to the caller's token: abandoning one leaves its outcome unknown.
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (DuplicateBillingReferenceException)
        {
            // Another instance created it between the lookup and the create.
            return await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken)
                ?? throw new SubscriptionInProgressException();
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(Subscriber subscriber, BillingCustomer customer,
        string planHandle, IReadOnlyList<CustomerSubscription> subscriptions)
    {
        var taken = subscriptions.Where(s => s.Reference is not null)
            .Select(s => s.Reference!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var attempt = 0; attempt < MaxReferenceAttempts; attempt++)
        {
            var reference = NextReference(subscriber, planHandle, taken);
            try
            {
                var created = await _billing.CreateSubscriptionAsync(customer.Id, planHandle, reference, CancellationToken.None);
                return new SubscribeResult(created, Created: true);
            }
            catch (DuplicateBillingReferenceException)
            {
                var winner = FindLive(await _billing.ListSubscriptionsAsync(customer.Id), planHandle);
                if (winner is not null)
                {
                    return new SubscribeResult(winner, Created: false);
                }

                // Only move past a reference that is provably held by a finished subscription.
                var holder = await _billing.FindSubscriptionByReferenceAsync(reference);
                if (holder is null || holder.IsLive)
                {
                    throw new SubscriptionInProgressException();
                }
                taken.Add(reference);
            }
            catch (BillingUnavailableException ex)
            {
                // A timeout or server error does not mean the create failed.
                _logger.LogWarning("Subscription create for plan {PlanHandle} had an unknown outcome; reconciling.", planHandle);
                var recovered = await TryFindByReferenceAsync(reference);
                if (recovered is null)
                {
                    throw new BillingUnavailableException(ex.RetryAfter, ex);
                }
                return new SubscribeResult(recovered, Created: true);
            }
        }

        throw new SubscriptionInProgressException();
    }

    private async Task<CustomerSubscription?> TryFindByReferenceAsync(string reference)
    {
        try
        {
            return await _billing.FindSubscriptionByReferenceAsync(reference);
        }
        catch (BillingException)
        {
            return null;
        }
    }

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s => s.IsLive && string.Equals(s.PlanHandle, planHandle, StringComparison.Ordinal));

    private static string NextReference(Subscriber subscriber, string planHandle, ISet<string> taken)
    {
        var sequence = 1;
        string reference;
        do
        {
            reference = $"{subscriber.Reference}:{planHandle}:{sequence++}";
        }
        while (taken.Contains(reference));
        return reference;
    }
}
