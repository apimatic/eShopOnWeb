using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscription use cases. Holds no state of its own: the billing system is the system of record,
/// and shoppers are found there by a reference derived from their user name.
/// </summary>
/// <remarks>
/// Duplicates are prevented twice over: <see cref="SubscriberLock"/> serializes requests in this
/// process, and the billing system's unique customer and subscription references stop requests
/// that run on different instances.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshoponweb:";

    private readonly IBillingGateway _billing;
    private readonly SubscriberLock _subscriberLock;

    public SubscriptionService(IBillingGateway billing, SubscriberLock subscriberLock)
    {
        _billing = billing;
        _subscriberLock = subscriberLock;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);

        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Name).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        // Reading must not create anything: no customer simply means no subscriptions.
        var customer = await _billing.FindCustomerByReferenceAsync(CustomerReference(subscriber), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken)
    {
        var plan = await GetSubscribablePlanAsync(planHandle, cancellationToken);
        var customerReference = CustomerReference(subscriber);

        using var _ = await _subscriberLock.AcquireAsync(customerReference, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var customer = await EnsureCustomerAsync(subscriber, customerReference);
        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, CancellationToken.None);

        var current = FindCurrent(subscriptions, plan);
        if (current is not null)
        {
            return new SubscribeResult(current, Created: false);
        }

        var reference = NextSubscriptionReference(customerReference, plan, subscriptions);
        try
        {
            // Writes are not tied to the caller: abandoning one half-way would leave its outcome unknown.
            var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference,
                CancellationToken.None);

            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex is BillingRequestRejectedException or BillingUnavailableException)
        {
            // Either another instance got there first, or the answer was lost. Ask the billing system which.
            var existing = await TryFindCurrentAsync(customer.Id, plan);
            if (existing is null)
            {
                throw;
            }

            var createdByThisRequest = ex is BillingUnavailableException && existing.Reference == reference;
            return new SubscribeResult(existing, createdByThisRequest);
        }
    }

    private async Task<SubscriptionPlan> GetSubscribablePlanAsync(string planHandle,
        CancellationToken cancellationToken)
    {
        // Only plans of the configured catalog can be bought, whatever else the billing site sells.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRequestRejectedException(new[]
            {
                $"Plan '{plan.Handle}' requires a payment method, which cannot be collected here yet."
            });
        }

        return plan;
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, string reference)
    {
        var customer = await _billing.FindCustomerByReferenceAsync(reference, CancellationToken.None);
        if (customer is not null)
        {
            return customer;
        }

        // eShopOnWeb accounts carry no personal name, and the billing system requires one.
        var localPart = subscriber.Email.Split('@')[0];
        var newCustomer = new NewBillingCustomer(reference, subscriber.Email,
            string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart, "Shopper");
        try
        {
            return await _billing.CreateCustomerAsync(newCustomer, CancellationToken.None);
        }
        catch (BillingException)
        {
            // The reference is unique, so a lost race or a lost answer shows up on a second lookup.
            var existing = await _billing.FindCustomerByReferenceAsync(reference, CancellationToken.None);
            if (existing is null)
            {
                throw;
            }

            return existing;
        }
    }

    private async Task<CustomerSubscription?> TryFindCurrentAsync(long customerId, SubscriptionPlan plan)
    {
        try
        {
            return FindCurrent(await _billing.ListSubscriptionsAsync(customerId, CancellationToken.None), plan);
        }
        catch (BillingException)
        {
            // The caller reports the original failure, which says more than this one.
            return null;
        }
    }

    private static CustomerSubscription? FindCurrent(IEnumerable<CustomerSubscription> subscriptions,
        SubscriptionPlan plan) =>
        subscriptions.FirstOrDefault(s => !s.HasEnded
            && string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));

    // The billing system treats user names as case-sensitive; eShopOnWeb does not.
    private static string CustomerReference(Subscriber subscriber) =>
        CustomerReferencePrefix + subscriber.UserName.ToLowerInvariant();

    /// <summary>
    /// Deterministic, so two instances racing for the same subscription pick the same reference and
    /// only one succeeds. The sequence number lets a shopper subscribe again after cancelling,
    /// because an ended subscription keeps its reference.
    /// </summary>
    private static string NextSubscriptionReference(string customerReference, SubscriptionPlan plan,
        IEnumerable<CustomerSubscription> subscriptions)
    {
        var prefix = $"{customerReference}:{plan.Handle}:";
        var last = subscriptions
            .Select(s => s.Reference is { } r && r.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(r.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                    ? n
                    : 0)
            .DefaultIfEmpty(0)
            .Max();

        return prefix + (last + 1).ToString(CultureInfo.InvariantCulture);
    }
}
