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
/// Subscription use cases. The billing system is the only store: the link between an
/// eShopOnWeb user and their billing records is a reference derived from the user name,
/// so it survives restarts and database resets.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string ReferencePrefix = "eshoponweb:";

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
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(SubscriberIdentity subscriber,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerAsync(CustomerReference(subscriber), cancellationToken);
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
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new PlanNotFoundException(planHandle);

        var customerReference = CustomerReference(subscriber);
        using var _ = await _locks.AcquireAsync(customerReference, cancellationToken);

        // From here on we write to the billing system. A caller who disconnects must not
        // abort half way, so the token is no longer observed.
        var customer = await EnsureCustomerAsync(subscriber, customerReference);

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, CancellationToken.None);
        var existing = FindLive(subscriptions, plan.Handle);
        if (existing is not null)
        {
            return new SubscribeResult(existing, Created: false);
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        var reference = SubscriptionReference(customerReference, plan.Handle, subscriptions);
        try
        {
            var created = await _billing.CreateSubscriptionAsync(
                new NewSubscription(customer.Id, plan.Handle, reference), CancellationToken.None);
            _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle}.", created.Id, plan.Handle);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.Rejected or BillingFailure.Unavailable)
        {
            // Either another instance enrolled this user first, or the response was lost
            // after the billing system had done the work. Both leave a live subscription behind.
            var winner = await TryFindLiveAsync(customer.Id, plan.Handle);
            if (winner is null) throw;

            _logger.LogWarning("Recovered subscription {SubscriptionId} after a failed create call.", winner.Id);
            return new SubscribeResult(winner, Created: false);
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(SubscriberIdentity subscriber, string reference)
    {
        var customer = await _billing.FindCustomerAsync(reference, CancellationToken.None);
        if (customer is not null)
        {
            return customer;
        }

        var (firstName, lastName) = DisplayName(subscriber);
        try
        {
            return await _billing.CreateCustomerAsync(
                new NewBillingCustomer(reference, firstName, lastName, subscriber.Email), CancellationToken.None);
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.Rejected or BillingFailure.Unavailable)
        {
            // The reference is unique, so a concurrent or unacknowledged create shows up here.
            customer = await _billing.FindCustomerAsync(reference, CancellationToken.None);
            if (customer is null) throw;
            return customer;
        }
    }

    private async Task<CustomerSubscription?> TryFindLiveAsync(long customerId, string planHandle)
    {
        try
        {
            return FindLive(await _billing.ListSubscriptionsAsync(customerId, CancellationToken.None), planHandle);
        }
        catch (BillingException)
        {
            return null; // report the original failure instead
        }
    }

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s => s.IsLive && string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));

    private static string CustomerReference(SubscriberIdentity subscriber) =>
        ReferencePrefix + subscriber.UserName.Trim().ToLowerInvariant();

    /// <summary>
    /// Deterministic, so that two instances racing to enroll the same user send the same
    /// value and only one succeeds. The suffix is the newest earlier subscription to this
    /// plan, which lets a user subscribe again after canceling.
    /// </summary>
    private static string SubscriptionReference(string customerReference, string planHandle,
        IEnumerable<CustomerSubscription> subscriptions)
    {
        var prefix = $"{customerReference}:{planHandle}:";
        var previous = subscriptions
            .Where(s => string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase)
                || (s.Reference?.StartsWith(prefix, StringComparison.Ordinal) ?? false))
            .Select(s => s.Id)
            .DefaultIfEmpty(0)
            .Max();

        return prefix + previous;
    }

    // eShopOnWeb accounts have no name fields, but the billing system requires both.
    private static (string FirstName, string LastName) DisplayName(SubscriberIdentity subscriber)
    {
        var localPart = subscriber.Email.Split('@')[0];
        return (string.IsNullOrWhiteSpace(localPart) ? subscriber.UserName : localPart, "(eShopOnWeb)");
    }
}
