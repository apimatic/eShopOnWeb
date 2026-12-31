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
    private const int MaxCreateAttempts = 3;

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

        // Resolve the plan first: an unknown handle must not leave a customer behind, and only
        // plans of the configured product family may be subscribed to.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerReference = BillingReferences.ForCustomer(subscriber.UserName);

        using (await _subscriberLock.AcquireAsync(customerReference, cancellationToken))
        {
            var customer = await EnsureCustomerAsync(subscriber, customerReference, cancellationToken);
            var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

            var existing = subscriptions.FirstOrDefault(s => IsCurrentFor(s, plan.Handle));
            if (existing is not null)
            {
                return new SubscribeResult(existing, Created: false);
            }

            // Maxio would accept the invoiced sign-up anyway, so the plan's setting is enforced here.
            if (plan.RequiresPaymentMethod)
            {
                throw new PaymentMethodRequiredException(plan.Handle);
            }

            return await CreateSubscriptionAsync(customer, customerReference, plan.Handle, subscriptions);
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        var customer = await _billing.FindCustomerByReferenceAsync(
            BillingReferences.ForCustomer(subscriber.UserName), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, string reference,
        CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        // eShopOnWeb accounts carry no personal name, which the billing system requires.
        var localPart = subscriber.Email.Split('@')[0];
        var newCustomer = new NewBillingCustomer(reference,
            FirstName: string.IsNullOrWhiteSpace(localPart) ? subscriber.UserName : localPart,
            LastName: "(eShopOnWeb)",
            subscriber.Email);

        try
        {
            // Writes are not tied to the request's cancellation: abandoning one half way leaves
            // its outcome unknown.
            return await _billing.CreateCustomerAsync(newCustomer, CancellationToken.None);
        }
        catch (DuplicateBillingReferenceException)
        {
            // Another instance created it between our lookup and our create.
            return await _billing.FindCustomerByReferenceAsync(reference, cancellationToken)
                ?? throw new BillingConflictException();
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(BillingCustomer customer, string customerReference,
        string planHandle, IReadOnlyList<BillingSubscription> subscriptions)
    {
        var generation = BillingReferences.NextGeneration(customerReference, planHandle, subscriptions);

        for (var attempt = 1; attempt <= MaxCreateAttempts; attempt++, generation++)
        {
            var reference = BillingReferences.ForSubscription(customerReference, planHandle, generation);
            try
            {
                var created = await _billing.CreateSubscriptionAsync(customer.Id, planHandle, reference, CancellationToken.None);
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for billing customer {CustomerId}",
                    created.Id, planHandle, customer.Id);
                return new SubscribeResult(created, Created: true);
            }
            catch (DuplicateBillingReferenceException)
            {
                var holder = await _billing.FindSubscriptionByReferenceAsync(reference, CancellationToken.None)
                    ?? throw new BillingConflictException();

                if (holder.CustomerId == customer.Id && IsCurrentFor(holder, planHandle))
                {
                    return new SubscribeResult(holder, Created: false);
                }
                // The reference belongs to an ended or since-migrated subscription: try the next one.
            }
            catch (BillingUnavailableException)
            {
                // The create may have succeeded without us hearing about it. Check before failing.
                var recovered = await TryFindSubscriptionAsync(reference);
                if (recovered is not null && recovered.CustomerId == customer.Id && IsCurrentFor(recovered, planHandle))
                {
                    _logger.LogWarning("Recovered subscription {SubscriptionId} after an unanswered create", recovered.Id);
                    return new SubscribeResult(recovered, Created: true);
                }
                throw;
            }
        }

        throw new BillingConflictException();
    }

    private async Task<BillingSubscription?> TryFindSubscriptionAsync(string reference)
    {
        try
        {
            return await _billing.FindSubscriptionByReferenceAsync(reference, CancellationToken.None);
        }
        catch (BillingException)
        {
            return null;
        }
    }

    private static bool IsCurrentFor(BillingSubscription subscription, string planHandle) =>
        !subscription.HasEnded
        && string.Equals(subscription.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase);
}
