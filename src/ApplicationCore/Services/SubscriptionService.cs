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

public class SubscriptionService : ISubscriptionService
{
    private const int MaxReferenceAttempts = 5;

    private readonly IBillingGateway _billing;
    private readonly SubscriberLock _subscriberLock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, SubscriberLock subscriberLock,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscriberLock = subscriberLock;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => SameHandle(p.Handle, planHandle.Trim()))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        using var _ = await _subscriberLock.AcquireAsync(subscriber.BillingReference, cancellationToken);

        var customer = await _billing.FindCustomerAsync(subscriber.BillingReference, cancellationToken);
        if (customer == null)
        {
            // Checked before creating the customer, so that a refused request leaves nothing behind.
            EnsureSellable(plan);
            customer = await CreateCustomerAsync(subscriber, cancellationToken);
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var samePlan = subscriptions.Where(s => SameHandle(s.PlanHandle, plan.Handle)).ToList();

        var current = samePlan.FirstOrDefault(s => !s.HasEnded);
        if (current != null)
        {
            return new SubscribeResult(current, AlreadySubscribed: true);
        }

        EnsureSellable(plan);

        return await CreateSubscriptionAsync(customer, plan, samePlan.Count, cancellationToken);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        var customer = await _billing.FindCustomerAsync(subscriber.BillingReference, cancellationToken);
        if (customer == null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    // No card is collected anywhere in this flow, so a plan that demands one cannot be sold here.
    private static void EnsureSellable(SubscriptionPlan plan)
    {
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingFailure.Rejected,
                $"Plan '{plan.Handle}' requires a payment method, which this store cannot collect.");
        }
    }

    private async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = subscriber.BillingReference;

        // eShopOnWeb accounts hold no personal name, but the billing system requires one.
        var firstName = subscriber.UserName.Split('@')[0];
        try
        {
            var created = await _billing.CreateCustomerAsync(
                new NewBillingCustomer(reference, firstName, "eShopOnWeb", subscriber.Email), cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId}.", created.Id);
            return created;
        }
        catch (DuplicateBillingReferenceException)
        {
            // Another instance created it between our lookup and our create.
            _logger.LogInformation("Billing customer already exists; reading it back.");
            return await _billing.FindCustomerAsync(reference, cancellationToken)
                ?? throw new BillingException(BillingFailure.Unavailable,
                    "Your billing account is still being set up. Please try again.");
        }
    }

    /// <summary>
    /// Creates the subscription under a reference that is deterministic for (customer, plan, sequence).
    /// Concurrent requests from separate instances therefore collide on the billing system's uniqueness
    /// check instead of creating two subscriptions.
    /// </summary>
    private async Task<SubscribeResult> CreateSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan,
        int previousSubscriptions, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxReferenceAttempts; attempt++)
        {
            var reference = $"{customer.Reference}:{plan.Handle}:{previousSubscriptions + attempt}";
            try
            {
                var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, cancellationToken);
                _logger.LogInformation("Created subscription {SubscriptionId} for billing customer {CustomerId}.",
                    created.Id, customer.Id);
                return new SubscribeResult(created, AlreadySubscribed: false);
            }
            catch (DuplicateBillingReferenceException)
            {
                _logger.LogInformation("Subscription reference already in use for billing customer {CustomerId}; reading it back.",
                    customer.Id);
                var holder = await _billing.FindSubscriptionAsync(reference, cancellationToken);
                if (holder == null)
                {
                    // Taken but not yet readable: a concurrent create is in flight. Moving on to the next
                    // sequence number here could create a duplicate.
                    break;
                }

                if (!holder.HasEnded && SameHandle(holder.PlanHandle, plan.Handle))
                {
                    return new SubscribeResult(holder, AlreadySubscribed: true);
                }

                // The reference belongs to an ended or since-migrated subscription; try the next one.
            }
        }

        _logger.LogWarning("Could not allocate a subscription reference for billing customer {CustomerId}.", customer.Id);
        throw new BillingException(BillingFailure.Unavailable,
            "Your subscription could not be confirmed. Check your subscriptions before trying again.");
    }

    private static bool SameHandle(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
