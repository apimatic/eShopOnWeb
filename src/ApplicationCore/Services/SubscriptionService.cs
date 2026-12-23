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
/// Subscription rules. Nothing is stored locally: billing records are found again through
/// references derived from the user, so they survive restarts and database re-creation.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxReferenceAttempts = 5;

    private readonly ISubscriptionBillingGateway _billing;
    private readonly SubscriberLock _subscriberLock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(ISubscriptionBillingGateway billing,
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
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // Only plans of the configured catalog can be subscribed to.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        using var held = await _subscriberLock.AcquireAsync(subscriber.Reference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var inFamily = subscriptions.Where(s => s.ProductFamilyHandle == plan.ProductFamilyHandle).ToList();

        var live = inFamily.FirstOrDefault(s => s.IsLive);
        if (live is not null)
        {
            return AlreadySubscribed(live, plan);
        }

        // Signing such a plan up anyway would silently turn it into an invoiced subscription.
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException(new[]
            {
                $"Plan '{plan.Handle}' requires a payment method, which cannot be collected here."
            });
        }

        // References stay taken after cancellation, hence the sequence number. Two concurrent
        // requests compute the same reference, and the billing system accepts only one of them.
        for (var attempt = 0; attempt < MaxReferenceAttempts; attempt++)
        {
            var reference = $"{subscriber.Reference}:{plan.ProductFamilyHandle}:{inFamily.Count + attempt}";
            try
            {
                // Not cancellable: a client disconnecting must not abandon a write half way.
                var created = await _billing.CreateSubscriptionAsync(
                    new NewSubscription(customer.Id, plan.Handle, reference), CancellationToken.None);

                _logger.LogInformation("Created subscription {SubscriptionId} on plan {PlanHandle} for billing customer {CustomerId}",
                    created.Id, plan.Handle, customer.Id);

                return new SubscribeResult(created, Created: true);
            }
            catch (DuplicateBillingReferenceException)
            {
                var holder = await _billing.FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (holder is { IsLive: true })
                {
                    return AlreadySubscribed(holder, plan);
                }
            }
            catch (BillingUnavailableException ex)
            {
                // The write may have succeeded even though we got no answer: check before reporting failure.
                _logger.LogWarning("Outcome of creating subscription for billing customer {CustomerId} is unknown: {Reason}",
                    customer.Id, ex.Message);

                var holder = await TryFindSubscriptionAsync(reference);
                if (holder is { IsLive: true })
                {
                    return string.Equals(holder.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase)
                        ? new SubscribeResult(holder, Created: true)
                        : throw new SubscriptionConflictException(holder);
                }

                throw;
            }
        }

        throw new BillingUnavailableException("Could not allocate a subscription reference. Please try again.");
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        // Reading never creates a billing customer.
        var customer = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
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
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (DuplicateBillingReferenceException)
        {
            // Another request created it between our lookup and our create.
            return await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken)
                ?? throw new BillingUnavailableException("The billing customer could not be read back. Please try again.");
        }
    }

    private async Task<CustomerSubscription?> TryFindSubscriptionAsync(string reference)
    {
        try
        {
            return await _billing.FindSubscriptionByReferenceAsync(reference, CancellationToken.None);
        }
        catch (BillingUnavailableException)
        {
            return null;
        }
    }

    private static SubscribeResult AlreadySubscribed(CustomerSubscription existing, SubscriptionPlan requested) =>
        string.Equals(existing.PlanHandle, requested.Handle, StringComparison.OrdinalIgnoreCase)
            ? new SubscribeResult(existing, Created: false)
            : throw new SubscriptionConflictException(existing);
}
