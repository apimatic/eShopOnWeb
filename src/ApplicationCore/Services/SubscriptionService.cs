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
/// Recurring subscriptions, with the billing system as the only record of who is subscribed to what.
/// Sign-up is idempotent in two layers: a per-user lock absorbs double-clicks within this process,
/// and deterministic customer/subscription references let the billing system reject duplicates
/// raised by another instance or by a retry after a lost response.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxReferenceAttempts = 5;

    private readonly IBillingGateway _billing;
    private readonly KeyedAsyncLock _locks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, KeyedAsyncLock locks, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _locks = locks;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string customerReference,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerAsync(customerReference, cancellationToken);
        if (customer == null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingValidationException(new[]
            {
                $"Plan '{plan.Handle}' requires a payment method, and card capture is not supported yet."
            });
        }

        using var _ = await _locks.AcquireAsync(subscriber.CustomerReference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);

        var history = (await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken))
            .Where(s => IsForPlan(s, plan))
            .ToList();

        var existing = history.FirstOrDefault(s => s.IsLive);
        if (existing != null)
        {
            _logger.LogInformation("Customer {0} already has subscription {1} to plan {2}.", customer.Id, existing.Id, plan.Handle);
            return new SubscribeResult(existing, AlreadySubscribed: true);
        }

        return await CreateSubscriptionAsync(customer, plan, history.Count);
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(subscriber.CustomerReference, cancellationToken);
        if (customer != null)
        {
            return customer;
        }

        try
        {
            // Writes deliberately ignore the request's cancellation: an aborted first click must not
            // leave us unsure whether the record was created.
            customer = await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
            _logger.LogInformation("Created billing customer {0}.", customer.Id);
            return customer;
        }
        catch (BillingException ex) when (ex is BillingValidationException or BillingUnavailableException)
        {
            // Either someone else created it first, or it was created and the response was lost.
            customer = await _billing.FindCustomerAsync(subscriber.CustomerReference, CancellationToken.None);
            if (customer == null)
            {
                throw;
            }
            return customer;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan, int previousCount)
    {
        // The reference is unique in the billing system and ended subscriptions keep theirs,
        // so the sequence number advances each time a user re-subscribes.
        for (var attempt = 1; ; attempt++)
        {
            var reference = $"{customer.Reference}:{plan.Handle}:{previousCount + attempt}";
            try
            {
                var created = await _billing.CreateSubscriptionAsync(
                    new NewSubscription(customer.Id, plan.Handle, reference), CancellationToken.None);
                _logger.LogInformation("Created subscription {0} to plan {1} for customer {2}.", created.Id, plan.Handle, customer.Id);
                return new SubscribeResult(created, AlreadySubscribed: false);
            }
            catch (BillingException ex) when (ex is BillingValidationException or BillingUnavailableException)
            {
                var holder = await _billing.FindSubscriptionAsync(reference, CancellationToken.None);
                if (holder == null)
                {
                    throw;
                }

                if (holder.CustomerId == customer.Id && holder.IsLive && IsForPlan(holder, plan))
                {
                    _logger.LogWarning("Subscription {0} was already created for reference of customer {1}.", holder.Id, customer.Id);
                    return new SubscribeResult(holder, AlreadySubscribed: true);
                }

                if (attempt >= MaxReferenceAttempts)
                {
                    throw;
                }
            }
        }
    }

    private static bool IsForPlan(CustomerSubscription subscription, SubscriptionPlan plan) =>
        string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase);
}
