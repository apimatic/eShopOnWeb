using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscribes eShopOnWeb users to plans held in the billing system.
/// </summary>
/// <remarks>
/// The billing system is the only store: customers and subscriptions are found again through references derived from
/// the user name, so there is no local mapping that could be lost or drift. Because the billing system enforces that
/// references are unique, deriving them deterministically is also what makes subscribing idempotent across servers.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const string CUSTOMER_REFERENCE_PREFIX = "eshoponweb:user:";

    // Serializes a user's subscribe requests within this process, so that a double-click normally does not even reach
    // the billing system twice. Striped rather than per user to keep memory bounded. Requests handled by different
    // servers are not covered by this; those are resolved by the unique references.
    private static readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billingGateway;
    private readonly ISubscriberDirectory _subscriberDirectory;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway,
        ISubscriberDirectory subscriberDirectory,
        IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _subscriberDirectory = subscriberDirectory;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        return _billingGateway.ListPlansAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var subscriber = await GetSubscriberAsync(userName);

        var customerId = await _billingGateway.FindCustomerIdAsync(GetCustomerReference(subscriber), cancellationToken);

        return customerId is null
            ? Array.Empty<PlanSubscription>()
            : await _billingGateway.ListSubscriptionsAsync(customerId.Value, cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var subscriber = await GetSubscriberAsync(userName);
        var customerReference = GetCustomerReference(subscriber);

        var plans = await _billingGateway.ListPlansAsync();
        var plan = plans.FirstOrDefault(p => IsSame(p.Handle, planHandle.Trim()))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var userLock = _locks[(uint)customerReference.GetHashCode() % _locks.Length];
        await userLock.WaitAsync();
        try
        {
            return await SubscribeAsync(subscriber, customerReference, plan);
        }
        finally
        {
            userLock.Release();
        }
    }

    private async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string customerReference, SubscriptionPlan plan)
    {
        var customerId = await _billingGateway.FindCustomerIdAsync(customerReference);
        IReadOnlyList<PlanSubscription> subscriptions = customerId is null
            ? Array.Empty<PlanSubscription>()
            : await _billingGateway.ListSubscriptionsAsync(customerId.Value);

        var current = subscriptions.FirstOrDefault(s => IsRunning(s, plan));
        if (current is not null)
        {
            return new SubscribeResult(current, Created: false);
        }

        // The billing system does not enforce this for invoiced subscriptions, so it has to be done here.
        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        customerId ??= await CreateCustomerAsync(customerReference, subscriber);

        return await CreateSubscriptionAsync(customerId.Value, plan, GetNextSubscriptionReference(customerReference, plan, subscriptions));
    }

    private async Task<long> CreateCustomerAsync(string customerReference, Subscriber subscriber)
    {
        try
        {
            var customerId = await _billingGateway.CreateCustomerAsync(customerReference, subscriber);
            _logger.LogInformation("Created billing customer {CustomerId}", customerId);
            return customerId;
        }
        catch (Exception ex) when (ex is BillingRequestRejectedException or BillingUnavailableException)
        {
            // Either another server created the customer first, or our own request succeeded but the answer got lost.
            var customerId = await _billingGateway.FindCustomerIdAsync(customerReference);
            if (customerId is null)
            {
                throw;
            }
            return customerId.Value;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(long customerId, SubscriptionPlan plan, string subscriptionReference)
    {
        try
        {
            var subscription = await _billingGateway.CreateSubscriptionAsync(customerId, plan.Handle, subscriptionReference);
            _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for billing customer {CustomerId}",
                subscription.Id, plan.Handle, customerId);
            return new SubscribeResult(subscription, Created: true);
        }
        catch (Exception ex) when (ex is BillingRequestRejectedException or BillingUnavailableException)
        {
            // Same reasoning as for customers: if the subscription exists after all, the user has what they asked for.
            var subscription = await _billingGateway.FindSubscriptionAsync(subscriptionReference);
            if (subscription is null || !IsRunning(subscription, plan))
            {
                throw;
            }
            _logger.LogWarning("Recovered subscription {SubscriptionId} after creating it failed: {Reason}", subscription.Id, ex.Message);
            return new SubscribeResult(subscription, Created: ex is BillingUnavailableException);
        }
    }

    private async Task<Subscriber> GetSubscriberAsync(string userName)
    {
        return await _subscriberDirectory.FindAsync(userName) ?? throw new SubscriberNotFoundException();
    }

    // Based on the user name, which like baskets and orders identifies the user, rather than on the generated user id,
    // which changes whenever the identity database is re-created and would orphan the customer in the billing system.
    private static string GetCustomerReference(Subscriber subscriber)
    {
        return CUSTOMER_REFERENCE_PREFIX + subscriber.UserName.ToLowerInvariant();
    }

    // References stay taken after a subscription has ended, so re-subscribing needs a new one. Counting up to the first
    // free number means that concurrent requests pick the same reference and only one of them can succeed.
    private static string GetNextSubscriptionReference(string customerReference, SubscriptionPlan plan, IEnumerable<PlanSubscription> subscriptions)
    {
        var taken = subscriptions.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return Enumerable.Range(1, int.MaxValue)
            .Select(number => $"{customerReference}:{plan.Handle}:{number}")
            .First(reference => !taken.Contains(reference));
    }

    private static bool IsRunning(PlanSubscription subscription, SubscriptionPlan plan)
    {
        return !subscription.HasEnded && IsSame(subscription.PlanHandle, plan.Handle);
    }

    private static bool IsSame(string? handle, string? otherHandle)
    {
        return string.Equals(handle, otherHandle, StringComparison.OrdinalIgnoreCase);
    }
}
