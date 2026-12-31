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

/// <remarks>
/// No mapping between users and billing records is stored locally. Both records carry a reference derived from the
/// user, and the billing system enforces that references are unique. That makes subscribing idempotent across
/// restarts, retries and multiple instances of this application, without any locking here.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxCreateAttempts = 3;
    private const int MaxPendingChecks = 10;
    private static readonly TimeSpan _pendingCheckInterval = TimeSpan.FromMilliseconds(500);

    private readonly ISubscriptionBillingGateway _billing;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(ISubscriptionBillingGateway billing, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        var customerId = await _billing.FindCustomerIdAsync(subscriber.BillingReference, cancellationToken);
        return customerId is null
            ? Array.Empty<CustomerSubscription>()
            : await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // Only plans on offer may be subscribed to; the billing site can hold other, unrelated products.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => IsSameHandle(p.Handle, planHandle))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerId = await EnsureCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);

        var running = subscriptions.FirstOrDefault(s => !s.HasEnded && IsSameHandle(s.PlanHandle, plan.Handle));
        if (running is not null)
        {
            return new SubscribeResult(await WaitWhilePendingAsync(running, cancellationToken), Created: false);
        }

        if (plan.RequiresPaymentMethod)
        {
            // Has to be enforced here: the billing system would accept an invoiced enrollment regardless.
            throw new BillingRejectedException($"Plan '{plan.Handle}' requires a payment method, which can't be provided through this API.");
        }

        var takenReferences = subscriptions.Select(s => s.Reference)
            .Where(r => r is not null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (int sequence = 1, attempts = 0; attempts < MaxCreateAttempts; sequence++)
        {
            // Ended subscriptions keep their reference, so re-subscribing after a cancellation takes the next one.
            var reference = subscriber.SubscriptionReference(plan.Handle, sequence);
            if (takenReferences.Contains(reference))
            {
                continue;
            }

            attempts++;
            try
            {
                var created = await _billing.CreateSubscriptionAsync(customerId, plan.Handle, reference, cancellationToken);
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle}.", created.Id, plan.Handle);
                return new SubscribeResult(await WaitWhilePendingAsync(created, cancellationToken), Created: true);
            }
            catch (BillingRejectedException)
            {
                // Refused either on its merits, or because a concurrent (or timed out, then retried) request
                // got there first. Whether the reference now exists tells the two apart.
                var existing = await _billing.FindSubscriptionAsync(reference, cancellationToken);
                if (existing is null)
                {
                    throw;
                }

                if (!existing.HasEnded)
                {
                    _logger.LogInformation("Subscription {SubscriptionId} was already created by another request.", existing.Id);
                    return new SubscribeResult(await WaitWhilePendingAsync(existing, cancellationToken), Created: false);
                }
            }
        }

        throw new BillingUnavailableException($"Could not find a free subscription reference for plan '{plan.Handle}'.");
    }

    /// <summary>
    /// A request that lost the race can see the winner's subscription before its signup is complete, when it has
    /// no final state and no billing date yet. Gives it a few seconds to settle.
    /// </summary>
    private async Task<CustomerSubscription> WaitWhilePendingAsync(CustomerSubscription subscription, CancellationToken cancellationToken)
    {
        for (var check = 0; subscription.IsPending && subscription.Reference is not null && check < MaxPendingChecks; check++)
        {
            await Task.Delay(_pendingCheckInterval, cancellationToken);
            var current = await _billing.FindSubscriptionAsync(subscription.Reference, cancellationToken);
            if (current is null || current.HasEnded)
            {
                throw new BillingUnavailableException($"The signup of subscription {subscription.Id} did not complete.");
            }

            subscription = current;
        }

        return subscription;
    }

    private async Task<long> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customerId = await _billing.FindCustomerIdAsync(subscriber.BillingReference, cancellationToken);
        if (customerId is not null)
        {
            return customerId.Value;
        }

        try
        {
            return await _billing.CreateCustomerAsync(subscriber, cancellationToken);
        }
        catch (BillingRejectedException)
        {
            // Same reasoning as for subscriptions: if it exists now, another request created it.
            customerId = await _billing.FindCustomerIdAsync(subscriber.BillingReference, cancellationToken);
            if (customerId is null)
            {
                throw;
            }

            return customerId.Value;
        }
    }

    private static bool IsSameHandle(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
