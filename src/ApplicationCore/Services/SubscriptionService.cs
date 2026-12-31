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
/// Subscription use cases. The billing system is the only store: shoppers are linked to it through
/// references derived from their user name, which (unlike the Identity user id under the in-memory
/// provider) survives restarts.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshoponweb:";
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

    public static string CustomerReferenceFor(SubscriberIdentity subscriber) =>
        CustomerReferencePrefix + subscriber.UserName.Trim().ToLowerInvariant();

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(SubscriberIdentity subscriber,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerAsync(CustomerReferenceFor(subscriber), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(SubscriberIdentity subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        // Only plans in the configured catalog can be bought, whatever else exists on the billing site.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new PlanNotFoundException(planHandle);

        var customerReference = CustomerReferenceFor(subscriber);
        using var _ = await _subscriberLock.AcquireAsync(customerReference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, customerReference, cancellationToken);

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var held = FindHeld(subscriptions, plan);
        if (held is not null)
        {
            return new SubscribeResult(held, AlreadySubscribed: true);
        }

        // The reference is deterministic, so two processes racing for the same signup collide in the
        // billing system and only one of them creates a subscription.
        var sequence = subscriptions.Count(s => s.IsForPlan(plan.Handle)) + 1;
        for (var attempt = 1; ; attempt++, sequence++)
        {
            var reference = $"{customerReference}:{plan.Handle}:{sequence}";
            try
            {
                // Not cancellable: abandoning a write half-way would leave its outcome unknown.
                var created = await _billing.CreateSubscriptionAsync(customer.Id, plan, reference, CancellationToken.None);
                _logger.LogInformation("Created subscription {0} to plan {1} for customer {2}.",
                    created.Id, plan.Handle, customer.Id);
                return new SubscribeResult(created, AlreadySubscribed: false);
            }
            catch (BillingRejectedException)
            {
                var holder = await _billing.FindSubscriptionAsync(reference, CancellationToken.None);
                if (holder is null || holder.CustomerId != customer.Id)
                {
                    throw; // A genuine refusal, not a clash of references.
                }

                if (holder.IsForPlan(plan.Handle) && !holder.IsEnded)
                {
                    return new SubscribeResult(holder, AlreadySubscribed: true);
                }

                if (attempt >= MaxReferenceAttempts)
                {
                    throw;
                }
            }
            catch (BillingUnavailableException)
            {
                // The request may have succeeded even though the response was lost.
                var recovered = await TryFindHeldAsync(customer.Id, plan);
                if (recovered is null)
                {
                    throw;
                }

                return new SubscribeResult(recovered, AlreadySubscribed: false);
            }
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(SubscriberIdentity subscriber, string reference,
        CancellationToken cancellationToken)
    {
        var existing = await _billing.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var at = subscriber.Email.IndexOf('@');
        var firstName = at > 0 ? subscriber.Email[..at] : subscriber.Email;
        try
        {
            // Identity holds no personal name, so derive a recognisable one from the email address.
            var created = await _billing.CreateCustomerAsync(
                new NewBillingCustomer(reference, firstName, "(eShopOnWeb)", subscriber.Email), CancellationToken.None);
            _logger.LogInformation("Created billing customer {0}.", created.Id);
            return created;
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Another process may have created it first, or the response to our own create was lost.
            var winner = await _billing.FindCustomerAsync(reference, CancellationToken.None);
            if (winner is null)
            {
                throw;
            }

            return winner;
        }
    }

    private async Task<CustomerSubscription?> TryFindHeldAsync(long customerId, SubscriptionPlan plan)
    {
        try
        {
            return FindHeld(await _billing.ListSubscriptionsAsync(customerId, CancellationToken.None), plan);
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Could not confirm whether the signup for customer {0} succeeded: {1}",
                customerId, ex.Message);
            return null;
        }
    }

    private static CustomerSubscription? FindHeld(IEnumerable<CustomerSubscription> subscriptions, SubscriptionPlan plan) =>
        subscriptions.FirstOrDefault(s => s.IsForPlan(plan.Handle) && !s.IsEnded);
}
