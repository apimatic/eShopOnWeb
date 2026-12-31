using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Subscribing is idempotent in three layers:
/// <list type="number">
/// <item>a per-user lock, so a double click on one instance is handled one request at a time;</item>
/// <item>a read before every write, so an existing subscription is returned rather than duplicated;</item>
/// <item>deterministic references that the billing system keeps unique, so requests racing across
/// instances, or retried after a timeout, cannot both succeed.</item>
/// </list>
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxReferenceAttempts = 5;

    private readonly IBillingGateway _billing;
    private readonly ISubscriberDirectory _subscribers;
    private readonly KeyedAsyncLock _locks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing,
        ISubscriberDirectory subscribers,
        KeyedAsyncLock locks,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscribers = subscribers;
        _locks = locks;
        _logger = logger;
    }

    /// <summary>
    /// How long to wait before looking again for a record that another request is still creating.
    /// </summary>
    public TimeSpan ReferenceLookupDelay { get; init; } = TimeSpan.FromSeconds(1);

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string userName,
        CancellationToken cancellationToken)
    {
        var subscriber = await GetSubscriberAsync(userName);
        var customerId = await _billing.FindCustomerIdAsync(
            BillingReferences.ForCustomer(subscriber.UserName), cancellationToken);
        if (customerId is null) return Array.Empty<BillingSubscription>();

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);

        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle,
        CancellationToken cancellationToken)
    {
        var subscriber = await GetSubscriberAsync(userName);

        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))
            ?? throw new PlanNotFoundException(planHandle);
        if (plan.RequiresPaymentMethod) throw new PaymentMethodRequiredException(plan.Handle);

        var customerReference = BillingReferences.ForCustomer(subscriber.UserName);
        using var _ = await _locks.AcquireAsync(customerReference, cancellationToken);

        // From here on we are writing. Don't abandon a request half way because the browser gave up
        // (which is exactly what happens to the first request of a double click); the gateway's own
        // timeout still applies.
        var customerId = await EnsureCustomerAsync(customerReference, subscriber);

        var existing = (await _billing.ListSubscriptionsAsync(customerId, CancellationToken.None))
            .Where(s => s.PlanHandle == plan.Handle)
            .ToList();

        var current = existing.FirstOrDefault(s => !s.IsEnded);
        if (current is not null) return new SubscribeResult(current, Created: false);

        return await CreateSubscriptionAsync(customerId, customerReference, plan.Handle, existing.Count + 1);
    }

    private async Task<Subscriber> GetSubscriberAsync(string userName) =>
        await _subscribers.FindAsync(userName) ?? throw new UnknownSubscriberException();

    private async Task<long> EnsureCustomerAsync(string reference, Subscriber subscriber)
    {
        var customerId = await _billing.FindCustomerIdAsync(reference, CancellationToken.None);
        if (customerId is not null) return customerId.Value;

        try
        {
            var created = await _billing.CreateCustomerAsync(reference, subscriber, CancellationToken.None);
            _logger.LogInformation("Created billing customer {0}", created);
            return created;
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Either somebody else created it first, or our request landed but the answer got lost.
            customerId = await FindAfterFailureAsync(ex,
                () => _billing.FindCustomerIdAsync(reference, CancellationToken.None));
            if (customerId is not null) return customerId.Value;
            throw;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(long customerId, string customerReference,
        string planHandle, int sequence)
    {
        for (var attempt = 0; attempt < MaxReferenceAttempts; attempt++, sequence++)
        {
            var reference = BillingReferences.ForSubscription(customerReference, planHandle, sequence);
            try
            {
                var created = await _billing.CreateSubscriptionAsync(customerId, planHandle, reference,
                    CancellationToken.None);
                _logger.LogInformation("Created subscription {0} to plan {1}", created.Id, planHandle);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
            {
                var holder = await FindAfterFailureAsync(ex,
                    () => _billing.FindSubscriptionAsync(reference, CancellationToken.None));

                if (holder is null)
                {
                    if (IsAboutReference(ex)) throw new SubscriptionConflictException();
                    throw;
                }

                if (holder.CustomerId == customerId && holder.PlanHandle == planHandle && !holder.IsEnded)
                {
                    return new SubscribeResult(await WaitWhilePendingAsync(reference, holder),
                        Created: ex is BillingUnavailableException);
                }

                // The reference belongs to an older record (ended, or since moved to another plan).
                _logger.LogInformation("Subscription reference for plan {0} is used by an older subscription {1}",
                    planHandle, holder.Id);
            }
        }

        throw new SubscriptionConflictException();
    }

    /// <summary>
    /// A subscription another request is still setting up reads as "pending" for a moment. Give it a
    /// chance to settle so the shopper is told its real state.
    /// </summary>
    private async Task<BillingSubscription> WaitWhilePendingAsync(string reference, BillingSubscription subscription)
    {
        try
        {
            for (var retry = 0; subscription.State == "pending" && retry < 3; retry++)
            {
                await Task.Delay(ReferenceLookupDelay);
                subscription = await _billing.FindSubscriptionAsync(reference, CancellationToken.None) ?? subscription;
            }
        }
        catch (BillingException lookupFailure)
        {
            _logger.LogWarning("Could not refresh a pending subscription: {0}", lookupFailure.Message);
        }

        return subscription;
    }

    /// <summary>
    /// Reads back the record a failed write may have collided with or produced. Returns nothing if
    /// there is none, so that the caller can rethrow the original failure.
    /// </summary>
    private async Task<T> FindAfterFailureAsync<T>(BillingException failure, Func<Task<T>> find)
    {
        try
        {
            var found = await find();
            // A "reference taken" refusal can arrive before the winning request is readable.
            for (var retry = 0; found is null && retry < 2 && IsAboutReference(failure); retry++)
            {
                await Task.Delay(ReferenceLookupDelay);
                found = await find();
            }

            return found;
        }
        catch (BillingException lookupFailure)
        {
            _logger.LogWarning("Could not read back after a failed billing write: {0}", lookupFailure.Message);
            return default!;
        }
    }

    private static bool IsAboutReference(BillingException exception) =>
        exception is BillingRejectedException rejected
        && rejected.Errors.Any(e => e.Contains("reference", StringComparison.OrdinalIgnoreCase));
}
