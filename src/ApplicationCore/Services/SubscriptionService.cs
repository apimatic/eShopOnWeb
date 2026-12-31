using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Keeps no local copy of customers or subscriptions: the billing system is the system of record, and users are
/// tied to it through references derived from their user name. That mapping survives a restart of this application
/// and, because references are unique in the billing system, also prevents duplicates across several instances.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string ReferencePrefix = "eshopweb";

    // Serializes a user's subscribe calls within this process, so a double-click normally costs only lookups.
    // Correctness does not depend on it. Striped to stay bounded; users sharing a stripe merely queue.
    private static readonly SemaphoreSlim[] _locks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private const int MaxPendingChecks = 6;
    private static readonly TimeSpan _pendingCheckInterval = TimeSpan.FromMilliseconds(500);

    private readonly IBillingGateway _billingGateway;

    public SubscriptionService(IBillingGateway billingGateway)
    {
        _billingGateway = billingGateway;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
        => _billingGateway.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<PlanSubscription>> GetSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billingGateway.FindCustomerAsync(CustomerReference(subscriber), cancellationToken);
        if (customer is null) return Array.Empty<PlanSubscription>();

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle)
    {
        var plans = await _billingGateway.ListPlansAsync();
        if (plans.All(p => p.Handle != planHandle)) throw new SubscriptionPlanNotFoundException(planHandle);

        var customerReference = CustomerReference(subscriber);
        var userLock = _locks[(uint)customerReference.GetHashCode() % _locks.Length];
        await userLock.WaitAsync();
        try
        {
            var customer = await EnsureCustomerAsync(customerReference, subscriber);
            return await EnsureSubscriptionAsync(customer, planHandle);
        }
        finally
        {
            userLock.Release();
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(string reference, Subscriber subscriber)
    {
        var customer = await _billingGateway.FindCustomerAsync(reference);
        if (customer is not null) return customer;

        try
        {
            return await _billingGateway.CreateCustomerAsync(reference, subscriber);
        }
        catch (Exception ex) when (IsPossiblyAlreadyCreated(ex))
        {
            customer = await TryFindAsync(() => _billingGateway.FindCustomerAsync(reference));
            if (customer is null) throw;
            return customer;
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(BillingCustomer customer, string planHandle)
    {
        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id);
        var current = subscriptions.FirstOrDefault(s => s.PlanHandle == planHandle && !s.HasEnded);
        if (current is not null) current = await WaitWhilePendingAsync(current);
        if (current is not null) return new SubscribeResult(current, WasCreated: false);

        var reference = NextSubscriptionReference(customer, planHandle, subscriptions);
        try
        {
            var created = await _billingGateway.CreateSubscriptionAsync(reference, customer.Id, planHandle);
            return new SubscribeResult(created, WasCreated: true);
        }
        catch (Exception ex) when (IsPossiblyAlreadyCreated(ex))
        {
            current = await TryFindAsync(() => _billingGateway.FindSubscriptionAsync(reference));
            if (current is not null) current = await WaitWhilePendingAsync(current);
            if (current is null) throw;
            return new SubscribeResult(current, WasCreated: false);
        }
    }

    // A concurrent request's signup may still be in progress: give it a moment, so that the user gets a definite answer.
    // Returns null if the signup came to nothing or the subscription has ended.
    private async Task<PlanSubscription?> WaitWhilePendingAsync(PlanSubscription subscription)
    {
        var current = subscription;
        for (var check = 0; current is { IsPending: true, Reference: not null } && check < MaxPendingChecks; check++)
        {
            await Task.Delay(_pendingCheckInterval);
            current = await _billingGateway.FindSubscriptionAsync(current.Reference);
        }

        return current is null || current.HasEnded ? null : current;
    }

    // A rejection may mean a concurrent request took the reference first; an outage may have hit after the request
    // was carried out. Both are settled by looking the reference up, never by blindly repeating the write.
    private static bool IsPossiblyAlreadyCreated(Exception ex)
        => ex is BillingRequestRejectedException or BillingUnavailableException;

    private static async Task<T?> TryFindAsync<T>(Func<Task<T?>> find) where T : class
    {
        try
        {
            return await find();
        }
        catch (BillingUnavailableException)
        {
            return null; // let the caller surface the original failure
        }
    }

    // Upper/lower case is not significant in user names, and tokens carry whatever casing was typed at sign-in.
    private static string CustomerReference(Subscriber subscriber)
        => $"{ReferencePrefix}:{subscriber.UserName.ToLowerInvariant()}";

    // Ended subscriptions keep their reference, so re-enrolling needs a new one. Taking the first free number means
    // that concurrent requests arrive at the same reference, and the billing system accepts only one of them.
    private static string NextSubscriptionReference(BillingCustomer customer, string planHandle,
        IReadOnlyList<PlanSubscription> subscriptions)
    {
        var used = subscriptions.Select(s => s.Reference).ToHashSet();
        return Enumerable.Range(1, subscriptions.Count + 1)
            .Select(n => $"{customer.Reference}:{planHandle}:{n}")
            .First(reference => !used.Contains(reference));
    }
}
