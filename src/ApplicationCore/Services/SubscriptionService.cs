using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscribes shoppers to recurring plans. The billing system is the only store: nothing is persisted locally.
/// </summary>
/// <remarks>
/// Duplicates are prevented by giving customers and subscriptions deterministic references, which the billing system keeps
/// unique. Two racing requests - even on different servers - compute the same reference, so only one create can succeed and
/// the other finds the winner's record. The same lookup settles creates whose response was lost.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const int MAX_CREATE_ATTEMPTS = 3;
    private const int MAX_PENDING_CHECKS = 10;
    private static readonly TimeSpan _pendingCheckInterval = TimeSpan.FromSeconds(1);

    // Spares a double-click on this server the round trip of a create that is bound to be rejected.
    private static readonly KeyedAsyncLock _subscriberLock = new();

    private readonly IBillingGateway _billingGateway;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway, IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billingGateway.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        var customerId = await _billingGateway.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions
            .OrderBy(s => s.HasEnded)
            .ThenByDescending(s => s.CreatedAt)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // Resolving the handle against the configured catalog keeps shoppers out of unrelated products on the billing site.
        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => p.Handle == planHandle)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(planHandle);
        }

        using var _ = await _subscriberLock.AcquireAsync(subscriber.Reference, cancellationToken);

        var customerId = await EnsureCustomerAsync(subscriber, cancellationToken);
        var result = await EnsureSubscriptionAsync(subscriber, customerId, planHandle, cancellationToken);
        return result with { Subscription = await WaitWhilePendingAsync(result.Subscription, cancellationToken) };
    }

    /// <summary>
    /// A request that lost a race can see the winner's subscription while it is still being set up, before it has a next
    /// billing date to confirm. That normally takes a few seconds; if it takes longer, the pending subscription is reported.
    /// </summary>
    private async Task<CustomerSubscription> WaitWhilePendingAsync(CustomerSubscription subscription,
        CancellationToken cancellationToken)
    {
        for (var check = 0; subscription is { IsPending: true, Reference: not null } && check < MAX_PENDING_CHECKS; check++)
        {
            await Task.Delay(_pendingCheckInterval, cancellationToken);
            try
            {
                subscription = await _billingGateway.FindSubscriptionAsync(subscription.Reference, cancellationToken) ?? subscription;
            }
            catch (BillingException)
            {
                // The subscription exists, which is what was asked for: do not turn that into a failure.
                break;
            }
        }
        return subscription;
    }

    private async Task<long> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var existingId = await _billingGateway.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (existingId is not null)
        {
            return existingId.Value;
        }

        try
        {
            var createdId = await _billingGateway.CreateCustomerAsync(subscriber, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId}", createdId);
            return createdId;
        }
        catch (BillingException)
        {
            // Lost a race, or lost the response: either way the customer may exist now.
            var customerId = await _billingGateway.FindCustomerAsync(subscriber.Reference, cancellationToken);
            if (customerId is null)
            {
                throw;
            }
            return customerId.Value;
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(Subscriber subscriber, long customerId, string planHandle,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId, cancellationToken);

            var current = subscriptions.FirstOrDefault(s => !s.HasEnded && s.PlanHandle == planHandle);
            if (current is not null)
            {
                return new SubscribeResult(current, Created: false);
            }

            var reference = NextSubscriptionReference(subscriber, planHandle, subscriptions);
            try
            {
                var created = await _billingGateway.CreateSubscriptionAsync(customerId, planHandle, reference, cancellationToken);
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for billing customer {CustomerId}",
                    created.Id, planHandle, customerId);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingException)
            {
                // Lost a race, or lost the response: either way the subscription may exist now.
                var existing = await _billingGateway.FindSubscriptionAsync(reference, cancellationToken);
                if (existing is { HasEnded: false })
                {
                    return new SubscribeResult(existing, Created: false);
                }

                // An ended match means our list was out of date; list again to pick the next reference.
                if (existing is null || attempt == MAX_CREATE_ATTEMPTS)
                {
                    throw;
                }
            }
        }
    }

    /// <summary>
    /// References are numbered so that a shopper can come back to a plan after an earlier subscription to it has ended.
    /// </summary>
    private static string NextSubscriptionReference(Subscriber subscriber, string planHandle,
        IEnumerable<CustomerSubscription> existing)
    {
        var used = existing.Select(s => s.Reference).ToHashSet();
        var number = 1;
        while (used.Contains(Format(number)))
        {
            number++;
        }
        return Format(number);

        string Format(int n) => $"{subscriber.Reference}:{planHandle}:{n}";
    }
}
