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
    private readonly IBillingGateway _billing;
    private readonly ISubscriberDirectory _subscribers;
    private readonly KeyedLock _locks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing,
        ISubscriberDirectory subscribers,
        KeyedLock locks,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscribers = subscribers;
        _locks = locks;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var subscriber = await GetSubscriberAsync(userName);

        // Only plans from the configured catalog may be subscribed to.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException(
                $"Plan '{plan.Handle}' requires a payment method, which this store cannot collect yet.");
        }

        var customerReference = BillingReferences.ForCustomer(subscriber.UserName);
        using var userLock = await _locks.AcquireAsync(customerReference, cancellationToken);

        var customer = await EnsureCustomerAsync(customerReference, subscriber, cancellationToken);

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var current = subscriptions.FirstOrDefault(s => !s.HasEnded && IsForPlan(s, plan));
        if (current is not null)
        {
            return new SubscribeResult(current, Created: false);
        }

        var reference = BillingReferences.ForNextSubscription(customerReference, plan.Handle, subscriptions);
        try
        {
            var created = await _billing.CreateSubscriptionAsync(
                new NewSubscription(customer.Id, plan.Handle, reference), cancellationToken);
            _logger.LogInformation("Created subscription {SubscriptionId} for plan {PlanHandle}.", created.Id, plan.Handle);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex)
        {
            // Either another instance won the race for this reference, or the outcome of the
            // create is unknown (e.g. a timeout). Reading the reference back settles both.
            var existing = await TryReadBackAsync(() => _billing.FindSubscriptionAsync(reference, cancellationToken));
            if (existing is not null && existing.CustomerId == customer.Id && !existing.HasEnded)
            {
                _logger.LogWarning("Subscription create failed ({Error}) but subscription {SubscriptionId} exists.",
                    ex.Message, existing.Id);
                return new SubscribeResult(existing, Created: false);
            }
            throw;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var subscriber = await GetSubscriberAsync(userName);
        var customer = await _billing.FindCustomerAsync(
            BillingReferences.ForCustomer(subscriber.UserName), cancellationToken);

        // A user who never subscribed has no billing customer; reading must not create one.
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    private async Task<Subscriber> GetSubscriberAsync(string userName) =>
        await _subscribers.FindByUserNameAsync(userName) ?? throw new UnknownSubscriberException();

    private async Task<BillingCustomer> EnsureCustomerAsync(string reference, Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        // eShopOnWeb does not collect names, but the provider requires them.
        var firstName = subscriber.Email.Split('@')[0];
        try
        {
            return await _billing.CreateCustomerAsync(
                new NewBillingCustomer(reference, firstName, "eShopOnWeb", subscriber.Email), cancellationToken);
        }
        catch (BillingException)
        {
            var existing = await TryReadBackAsync(() => _billing.FindCustomerAsync(reference, cancellationToken));
            if (existing is not null)
            {
                return existing;
            }
            throw;
        }
    }

    // Used while handling a failed write: a failed read must not replace the original error.
    private async Task<T?> TryReadBackAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Could not verify the outcome of a billing write: {Error}", ex.Message);
            return null;
        }
    }

    private static bool IsForPlan(CustomerSubscription subscription, SubscriptionPlan plan) =>
        string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase);
}
