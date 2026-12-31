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
/// Subscription use cases. The billing system is the only store: the link between a shopper
/// and their billing customer is a reference derived from the user name, so it survives
/// restarts and needs no local mapping table.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string ReferencePrefix = "eshoponweb";

    private readonly IBillingGateway _billing;
    private readonly KeyedAsyncLock _subscriberLock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing,
        KeyedAsyncLock subscriberLock,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscriberLock = subscriberLock;
        _logger = logger;
    }

    public static string CustomerReferenceFor(string userName) =>
        $"{ReferencePrefix}:{userName.Trim().ToLowerInvariant()}";

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerAsync(CustomerReferenceFor(subscriber.UserName), cancellationToken);
        if (customer is null) return Array.Empty<CustomerSubscription>();

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerReference = CustomerReferenceFor(subscriber.UserName);

        // A double-click must not get past the "already subscribed?" check twice.
        using var held = await _subscriberLock.AcquireAsync(customerReference, cancellationToken);

        var customer = await _billing.FindCustomerAsync(customerReference, cancellationToken);
        IReadOnlyList<CustomerSubscription> subscriptions = customer is null
            ? Array.Empty<CustomerSubscription>()
            : await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

        var existing = FindLive(subscriptions, plan.Handle);
        if (existing is not null) return new SubscribeResult(existing, Created: false);

        // No card capture exists, so a plan that demands one cannot be sold here.
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException(new[]
            {
                $"Plan '{plan.Handle}' requires a payment method, which cannot be collected here yet."
            });
        }

        customer ??= await CreateCustomerAsync(customerReference, subscriber);

        var reference = NextSubscriptionReference(customer.Id, plan.Handle, subscriptions);
        try
        {
            // Not tied to the request: abandoning a create midway would leave its outcome unknown
            // and release the lock while the billing system is still working on it.
            var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference,
                CancellationToken.None);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Either another instance won the race (the reference is unique) or the response
            // was lost after the subscription was made. Ask the system of record.
            var recovered = await TryFindLiveAsync(customer.Id, plan.Handle);
            if (recovered is null) throw;

            _logger.LogWarning("Subscription {SubscriptionId} exists despite a failed create call.", recovered.Id);
            return new SubscribeResult(recovered,
                Created: ex is BillingUnavailableException && recovered.Reference == reference);
        }
    }

    private async Task<BillingCustomer> CreateCustomerAsync(string reference, Subscriber subscriber)
    {
        // eShopOnWeb keeps no personal names, and the billing system requires them.
        var firstName = subscriber.Email.Split('@')[0];
        try
        {
            return await _billing.CreateCustomerAsync(reference, firstName, "Shopper", subscriber.Email,
                CancellationToken.None);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // References are unique, so a concurrent or half-finished create is found here.
            var customer = await _billing.FindCustomerAsync(reference, CancellationToken.None);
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
        catch (BillingException ex)
        {
            _logger.LogWarning("Could not check for an existing subscription: {Reason}", ex.Message);
            return null;
        }
    }

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s => s.IsLive &&
            string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));

    // Deterministic, so that two instances racing for the same signup pick the same value and the
    // billing system rejects the second. A canceled subscription keeps its reference, hence the counter.
    private static string NextSubscriptionReference(long customerId, string planHandle,
        IReadOnlyList<CustomerSubscription> subscriptions)
    {
        var taken = subscriptions.Select(s => s.Reference).ToHashSet(StringComparer.Ordinal);
        for (var attempt = 1; ; attempt++)
        {
            var reference = $"{ReferencePrefix}:{customerId}:{planHandle}:{attempt}";
            if (!taken.Contains(reference)) return reference;
        }
    }
}
