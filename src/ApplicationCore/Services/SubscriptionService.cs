using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Enrolls shoppers in plans without ever creating a duplicate customer or subscription.
///
/// Nothing is stored locally. Customer and subscription references are derived from the user name and plan,
/// and the billing system rejects a reference it has already seen. That holds across app instances, restarts
/// and retries of requests whose outcome was lost.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    // Serializes subscribe calls per user within this process, so a double-click normally finds the first
    // click's subscription instead of colliding with it. Striped to keep the number of locks fixed.
    private static readonly SemaphoreSlim[] _userLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billingGateway;

    public SubscriptionService(IBillingGateway billingGateway)
    {
        _billingGateway = billingGateway;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync()
    {
        var plans = await _billingGateway.ListPlansAsync();
        return plans.OrderBy(plan => plan.Price).ThenBy(plan => plan.Name).ToList();
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userName)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var customerId = await _billingGateway.FindCustomerIdAsync(CustomerReference(userName));
        if (customerId is null)
        {
            return Array.Empty<Subscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId.Value);
        return subscriptions.OrderByDescending(subscription => subscription.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle)
    {
        Guard.Against.NullOrWhiteSpace(subscriber.UserName, nameof(subscriber.UserName));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // Only plans from the configured catalog may be subscribed to, not every product on the billing site.
        var plans = await _billingGateway.ListPlansAsync();
        var plan = plans.FirstOrDefault(p => IsPlan(p.Handle, planHandle.Trim()))
            ?? throw new PlanNotFoundException(planHandle);

        var customerReference = CustomerReference(subscriber.UserName);
        var userLock = _userLocks[(uint)customerReference.GetHashCode() % _userLocks.Length];

        await userLock.WaitAsync();
        try
        {
            var customerId = await EnsureCustomerAsync(customerReference, subscriber.Email);
            return await EnsureSubscriptionAsync(customerReference, customerId, plan);
        }
        finally
        {
            userLock.Release();
        }
    }

    private async Task<long> EnsureCustomerAsync(string reference, string email)
    {
        var customerId = await _billingGateway.FindCustomerIdAsync(reference);
        if (customerId is not null)
        {
            return customerId.Value;
        }

        try
        {
            return await _billingGateway.CreateCustomerAsync(reference, email);
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Another instance may have created the customer first, or our request may have succeeded
            // without us seeing the response.
            customerId = await _billingGateway.FindCustomerIdAsync(reference);
            if (customerId is null)
            {
                throw;
            }

            return customerId.Value;
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(string customerReference, long customerId, SubscriptionPlan plan)
    {
        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId);

        var current = subscriptions
            .Where(subscription => !subscription.HasEnded && IsPlan(subscription.PlanHandle, plan.Handle))
            .MaxBy(subscription => subscription.CreatedAt);
        if (current is not null)
        {
            return new SubscribeResult(current, Created: false);
        }

        var reference = NextSubscriptionReference(customerReference, plan, subscriptions);
        try
        {
            var created = await _billingGateway.CreateSubscriptionAsync(reference, customerId, plan);
            return new SubscribeResult(created, Created: true);
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Same reasoning as for the customer: the reference tells us whether the enrollment exists.
            var existing = await _billingGateway.FindSubscriptionAsync(reference);
            if (existing is null)
            {
                throw;
            }

            return new SubscribeResult(existing, Created: false);
        }
    }

    private static bool IsPlan(string? handle, string planHandle) =>
        string.Equals(handle, planHandle, StringComparison.OrdinalIgnoreCase);

    // The token carries the user name as typed at login, so casing has to be normalized (as Identity does)
    // for the same user to always map to the same customer.
    private static string CustomerReference(string userName) =>
        $"eshop-customer-{Hash(userName.Trim().Normalize().ToUpperInvariant())}";

    // An ended subscription keeps its reference forever, so each re-enrollment takes the next number.
    // Concurrent requests see the same history, compute the same reference, and only one can win.
    private static string NextSubscriptionReference(string customerReference, SubscriptionPlan plan,
        IEnumerable<Subscription> subscriptions)
    {
        var prefix = $"eshop-subscription-{Hash($"{customerReference}/{plan.Handle.ToUpperInvariant()}")}-";

        var last = subscriptions
            .Where(subscription => subscription.Reference?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .Select(subscription => int.TryParse(subscription.Reference![prefix.Length..], NumberStyles.None,
                CultureInfo.InvariantCulture, out var number) ? number : 0)
            .DefaultIfEmpty(0)
            .Max();

        return $"{prefix}{last + 1}";
    }

    // Hashing bounds the length and keeps email addresses out of request URLs, and so out of logs.
    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32].ToLowerInvariant();
}
