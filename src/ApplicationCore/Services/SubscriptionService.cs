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
/// Subscription use cases. Nothing is stored locally: the billing system is the record, and the shopper is
/// linked to it through unique references, which keeps the operations safe to repeat.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int CreateAttempts = 3;

    private readonly IBillingGateway _billing;
    private readonly SubscriberLock _subscriberLock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing,
        SubscriberLock subscriberLock,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscriberLock = subscriberLock;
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
        var customerId = await _billing.FindCustomerIdAsync(subscriber.Reference, cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions
            .Where(s => string.Equals(s.ProductFamilyHandle, _billing.CatalogHandle, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.CreatedAt)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        using var subscriberLock = await _subscriberLock.AcquireAsync(subscriber.Reference, cancellationToken);

        var customerId = await EnsureCustomerAsync(subscriber, cancellationToken);
        var referencesInUse = new HashSet<string>(StringComparer.Ordinal);

        for (var attempt = 1; attempt <= CreateAttempts; attempt++)
        {
            var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);
            var current = subscriptions
                .Where(s => !s.IsEnded && IsForPlan(s, plan))
                .OrderBy(s => s.CreatedAt)
                .FirstOrDefault();
            if (current != null)
            {
                return new SubscribeResult(current, AlreadySubscribed: true);
            }

            if (plan.RequiresPaymentMethod)
            {
                throw new BillingRejectedException(new[]
                {
                    $"Plan '{plan.Handle}' requires a payment method, which this shop cannot collect yet."
                });
            }

            referencesInUse.UnionWith(subscriptions.Select(s => s.Reference).OfType<string>());
            var reference = NextReference(subscriber, plan, referencesInUse);

            try
            {
                // Once a write is on the wire it is not abandoned because the caller went away.
                var created = await _billing.CreateSubscriptionAsync(customerId, plan.Handle, reference, CancellationToken.None);
                _logger.LogInformation("Created subscription {0} to plan {1}.", created.Id, plan.Handle);
                return new SubscribeResult(created, AlreadySubscribed: false);
            }
            catch (BillingRejectedException ex) when (ex.IsDuplicateReference)
            {
                // Another instance got there first. The next pass picks up its subscription. A reference is only
                // skipped when it provably belongs to something that cannot be that subscription.
                var holder = await _billing.FindSubscriptionAsync(reference, cancellationToken);
                if (holder != null && (holder.IsEnded || holder.CustomerId != customerId))
                {
                    referencesInUse.Add(reference);
                }
            }
            catch (BillingUnavailableException ex) when (ex.OutcomeUnknown)
            {
                _logger.LogWarning("Creating a subscription to plan {0} was not confirmed; checking the billing system.", plan.Handle);
                var created = await _billing.FindSubscriptionAsync(reference, CancellationToken.None);
                if (created != null && created.CustomerId == customerId)
                {
                    return new SubscribeResult(created, AlreadySubscribed: false);
                }
                throw;
            }
        }

        throw new BillingUnavailableException("The subscription is still being processed. Please try again shortly.");
    }

    private async Task<long> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var existing = await _billing.FindCustomerIdAsync(subscriber.Reference, cancellationToken);
        if (existing != null)
        {
            return existing.Value;
        }

        try
        {
            var customerId = await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
            _logger.LogInformation("Created billing customer {0}.", customerId);
            return customerId;
        }
        catch (BillingException ex) when (ex is BillingRejectedException { IsDuplicateReference: true }
                                             or BillingUnavailableException { OutcomeUnknown: true })
        {
            var created = await _billing.FindCustomerIdAsync(subscriber.Reference, CancellationToken.None);
            if (created is null)
            {
                throw;
            }
            return created.Value;
        }
    }

    private static bool IsForPlan(CustomerSubscription subscription, SubscriptionPlan plan) =>
        string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The first unused "{shopper}:{plan}:{n}". Concurrent requests see the same history and so compute the same
    /// reference, which lets the billing system reject all but one of them. Ended subscriptions keep their
    /// reference, hence the counter.
    /// </summary>
    private static string NextReference(Subscriber subscriber, SubscriptionPlan plan, ISet<string> referencesInUse)
    {
        for (var sequence = 1; ; sequence++)
        {
            var reference = $"{subscriber.Reference}:{plan.Handle}:{sequence}";
            if (!referencesInUse.Contains(reference))
            {
                return reference;
            }
        }
    }
}
