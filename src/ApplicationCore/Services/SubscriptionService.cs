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
/// Subscription use cases. The billing system is the only store of customers and subscriptions, so
/// nothing is lost on restart. Duplicates are prevented three ways:
/// <list type="number">
/// <item>requests for one user are serialized within this process;</item>
/// <item>an existing subscription to the plan is returned instead of creating another;</item>
/// <item>customer and subscription references are derived from the user, and the billing system keeps
/// them unique, which covers several instances and retries after a lost response.</item>
/// </list>
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string ReferencePrefix = "eshop:";
    private const int MaxReferenceAttempts = 10;
    private const int FindAttemptsAfterDuplicate = 4;
    private const int PendingRereads = 3;

    private readonly IBillingGateway _billing;
    private readonly KeyedAsyncLock _locks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, KeyedAsyncLock locks, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _locks = locks;
        _logger = logger;
    }

    /// <summary>
    /// Built from the user name rather than the Identity id: the id differs between databases
    /// (and on every restart of the in-memory one).
    /// </summary>
    public static string CustomerReference(string userName) =>
        ReferencePrefix + userName.Trim().ToLowerInvariant();

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerAsync(CustomerReference(userName), cancellationToken);
        if (customer is null)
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
        var plan = plans.FirstOrDefault(p => SameHandle(p.Handle, planHandle))
            ?? throw new PlanNotFoundException(planHandle);

        var customerReference = CustomerReference(subscriber.UserName);
        using var userLock = await _locks.AcquireAsync(customerReference, cancellationToken);

        // From here on billing state may change. A client that disconnects (a second click often cancels
        // the first request) must not abandon a write half way; the gateway's own timeout bounds the calls.
        var customer = await EnsureCustomerAsync(subscriber, customerReference);
        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, CancellationToken.None);

        var existing = subscriptions.FirstOrDefault(s => IsCurrentFor(s, plan));
        if (existing is not null)
        {
            _logger.LogInformation("Subscription {SubscriptionId} already exists; nothing created.", existing.Id);
            return new SubscribeResult(await SettleAsync(existing), Created: false);
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        var ordinal = subscriptions.Count(s => SameHandle(s.PlanHandle, plan.Handle)) + 1;
        return await CreateSubscriptionAsync(plan, customerReference, ordinal);
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, string reference)
    {
        var customer = await _billing.FindCustomerAsync(reference, CancellationToken.None);
        if (customer is not null)
        {
            return customer;
        }

        // The billing system requires a first and last name; eShopOnWeb accounts only have an email.
        var atSign = subscriber.Email.IndexOf('@');
        var firstName = atSign > 0 ? subscriber.Email[..atSign] : subscriber.Email;

        try
        {
            return await _billing.CreateCustomerAsync(
                new NewBillingCustomer(reference, firstName, "eShopOnWeb", subscriber.Email), CancellationToken.None);
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Another request may have created the customer, or ours succeeded and the response was lost.
            var created = await FindAfterFailedCreateAsync(
                () => _billing.FindCustomerAsync(reference, CancellationToken.None), ex);
            if (created is not null)
            {
                return created;
            }
            throw;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(SubscriptionPlan plan, string customerReference, int ordinal)
    {
        for (var attempt = 0; attempt < MaxReferenceAttempts; attempt++, ordinal++)
        {
            var reference = $"{customerReference}:{plan.Handle}:{ordinal}";
            try
            {
                var created = await _billing.CreateSubscriptionAsync(
                    new NewSubscription(customerReference, plan.Handle, reference), CancellationToken.None);
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle}.",
                    created.Id, plan.Handle);
                return new SubscribeResult(created, Created: true);
            }
            catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException)
            {
                var holder = await FindAfterFailedCreateAsync(
                    () => _billing.FindSubscriptionAsync(reference, CancellationToken.None), ex);

                if (holder is not null && IsCurrentFor(holder, plan))
                {
                    _logger.LogWarning("Recovered subscription {SubscriptionId} after a failed create.", holder.Id);
                    // A lost response means this request created it; a duplicate means another one did.
                    return new SubscribeResult(await SettleAsync(holder), Created: ex is BillingUnavailableException);
                }

                if (ex is not DuplicateBillingReferenceException)
                {
                    throw;
                }

                if (holder is null)
                {
                    break;
                }
                // The reference belongs to an older, ended subscription: try the next one.
            }
        }

        throw new SubscriptionPendingException();
    }

    /// <summary>
    /// A subscription another request is still creating reads as "pending" for a moment. Waits briefly so the
    /// shopper is told its real state, and returns it as it is if that takes longer.
    /// </summary>
    private async Task<CustomerSubscription> SettleAsync(CustomerSubscription subscription)
    {
        for (var attempt = 1; attempt <= PendingRereads; attempt++)
        {
            if (subscription.State != "pending" || subscription.Reference is null) break;

            await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt));
            subscription = await _billing.FindSubscriptionAsync(subscription.Reference, CancellationToken.None)
                ?? subscription;
        }
        return subscription;
    }

    private static async Task<T?> FindAfterFailedCreateAsync<T>(Func<Task<T?>> find, Exception failure) where T : class
    {
        // A duplicate means the record exists but may not be readable yet, so give it a moment.
        var attempts = failure is DuplicateBillingReferenceException ? FindAttemptsAfterDuplicate : 1;

        for (var attempt = 1; ; attempt++)
        {
            var found = await find();
            if (found is not null || attempt == attempts)
            {
                return found;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt));
        }
    }

    private static bool IsCurrentFor(CustomerSubscription subscription, SubscriptionPlan plan) =>
        !subscription.IsEnded && SameHandle(subscription.PlanHandle, plan.Handle);

    private static bool SameHandle(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
