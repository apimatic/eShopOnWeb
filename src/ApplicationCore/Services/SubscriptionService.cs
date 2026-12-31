using System;
using System.Collections.Generic;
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
/// Subscribes shoppers to plans.
/// </summary>
/// <remarks>
/// No user-to-subscription mapping is stored locally. Customers and subscriptions are created under references derived
/// from the user and plan, and the billing system enforces that references are unique. That makes subscribing idempotent
/// across double-clicks, retries, restarts and multiple app instances.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    // Serializes subscribe calls for the same user within this process, so a double-click normally finds the first
    // click's subscription. It is an optimization; unique references are what protects against other instances.
    private static readonly SemaphoreSlim[] _userLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billingGateway;
    private readonly ISubscriberLookup _subscriberLookup;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway,
        ISubscriberLookup subscriberLookup,
        IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _subscriberLookup = subscriberLookup;
        _logger = logger;
    }

    public Task<IReadOnlyList<BillingPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _billingGateway.ListPlansAsync(cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var subscriber = await GetSubscriberAsync(userName);

        // Only plans from the configured catalog can be subscribed to, whatever else exists on the billing site.
        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException($"The plan '{plan.Handle}' requires a payment method, which cannot be collected here.");
        }

        var customerReference = GetCustomerReference(subscriber);
        var userLock = _userLocks[(uint)customerReference.GetHashCode() % _userLocks.Length];
        await userLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(customerReference, subscriber, cancellationToken);
            return await EnsureSubscriptionAsync(customer, plan, cancellationToken);
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string userName,
        CancellationToken cancellationToken = default)
    {
        var subscriber = await GetSubscriberAsync(userName);
        var customer = await _billingGateway.FindCustomerAsync(GetCustomerReference(subscriber), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    private async Task<Subscriber> GetSubscriberAsync(string userName)
        => await _subscriberLookup.FindByUserNameAsync(userName) ?? throw new SubscriberNotFoundException();

    private async Task<BillingCustomer> EnsureCustomerAsync(string reference, Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        var existing = await _billingGateway.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        // Billing customers need a first and last name, but eShopOnWeb accounts only have an email address.
        var firstName = subscriber.Email.Split('@')[0];
        try
        {
            var created = await _billingGateway.CreateCustomerAsync(reference, firstName, "Shopper", subscriber.Email, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId} with reference {Reference}", created.Id, reference);
            return created;
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Either a concurrent request took the reference first, or our own request went through but its response was lost.
            var recovered = await RecoverAsync(() => _billingGateway.FindCustomerAsync(reference, cancellationToken));
            if (recovered is null)
            {
                throw;
            }

            return recovered;
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(BillingCustomer customer, BillingPlan plan,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var current = subscriptions.FirstOrDefault(s => IsCurrent(s, plan));
        if (current is not null)
        {
            return new SubscribeResult(current, AlreadySubscribed: true);
        }

        var reference = GetNextSubscriptionReference(customer, plan, subscriptions);
        try
        {
            var created = await _billingGateway.CreateSubscriptionAsync(reference, customer.Id, plan.Handle, cancellationToken);
            _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} with reference {Reference}",
                created.Id, plan.Handle, reference);
            return new SubscribeResult(created, AlreadySubscribed: false);
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            var recovered = await RecoverAsync(() => _billingGateway.FindSubscriptionAsync(reference, cancellationToken));
            if (recovered is null || !IsCurrent(recovered, plan))
            {
                throw;
            }

            // A rejection means another request owns the reference; otherwise our own request succeeded unnoticed.
            _logger.LogWarning("Recovered subscription {SubscriptionId} with reference {Reference} after: {Error}",
                recovered.Id, reference, ex.Message);
            return new SubscribeResult(recovered, AlreadySubscribed: ex is BillingRejectedException);
        }
    }

    private static bool IsCurrent(BillingSubscription subscription, BillingPlan plan)
        => !subscription.HasEnded && subscription.PlanId == plan.Id;

    /// <summary>
    /// Looks up what a failed create may have left behind; null if that can't be determined, so the original error surfaces.
    /// </summary>
    private static async Task<T?> RecoverAsync<T>(Func<Task<T?>> find) where T : class
    {
        try
        {
            return await find();
        }
        catch (BillingUnavailableException)
        {
            return null;
        }
    }

    /// <summary>
    /// The name is hashed because it is unbounded in length, and keeps personal data out of request URLs and logs.
    /// </summary>
    private static string GetCustomerReference(Subscriber subscriber)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(subscriber.Key));
        return $"eshopweb-user-{Convert.ToHexString(hash, 0, 16).ToLowerInvariant()}";
    }

    /// <summary>
    /// Picks the first free number, so that concurrent requests compete for the same reference and only one wins, while
    /// a shopper whose earlier subscription ended (and still holds its reference) can subscribe again.
    /// </summary>
    private static string GetNextSubscriptionReference(BillingCustomer customer, BillingPlan plan,
        IEnumerable<BillingSubscription> existing)
    {
        var taken = existing.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var number = 1; ; number++)
        {
            var candidate = $"{customer.Reference}-{plan.Handle}-{number}";
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }
}
