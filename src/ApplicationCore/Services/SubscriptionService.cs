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
/// Orchestrates subscribing against the billing system of record. No local copy of customers or subscriptions
/// is kept: both are found again through the references in <see cref="BillingReferences"/>.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MAX_CREATE_ATTEMPTS = 3;

    // How long to look for the result of a competing or unconfirmed create before giving up.
    private static readonly TimeSpan[] _reconcileDelays =
    {
        TimeSpan.Zero, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)
    };

    // Serializes a user's concurrent subscribe calls within this process, so a double-click normally costs no
    // rejected call. Correctness across processes rests on the billing system's unique references instead.
    private static readonly SemaphoreSlim[] _userLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billing;
    private readonly ISubscriberDirectory _subscribers;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, ISubscriberDirectory subscribers, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscribers = subscribers;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var subscriber = await GetSubscriberAsync(userName);

        var customerId = await _billing.FindCustomerIdAsync(BillingReferences.ForCustomer(subscriber.UserName), cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<Subscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions.OrderBy(s => s.HasEnded).ThenByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        var subscriber = await GetSubscriberAsync(userName);

        // Only plans published in the configured catalog may be subscribed to, not any plan on the billing site.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerReference = BillingReferences.ForCustomer(subscriber.UserName);
        var userLock = _userLocks[(uint)customerReference.GetHashCode() % (uint)_userLocks.Length];
        await userLock.WaitAsync(cancellationToken);
        try
        {
            return await SubscribeAsync(subscriber, customerReference, plan, cancellationToken);
        }
        finally
        {
            userLock.Release();
        }
    }

    private async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string customerReference, SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        var customerId = await _billing.FindCustomerIdAsync(customerReference, cancellationToken);

        for (var attempt = 1; ; attempt++)
        {
            IReadOnlyList<Subscription> existing = customerId is null
                ? Array.Empty<Subscription>()
                : await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);

            var current = existing.FirstOrDefault(s => !s.HasEnded && string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));
            if (current is not null)
            {
                return new SubscribeResult(current, Created: false);
            }

            if (plan.RequiresPaymentMethod)
            {
                throw new BillingRejectedException($"Plan '{plan.Handle}' requires a payment method, which cannot be provided here.");
            }

            if (customerId is null)
            {
                customerId = await CreateCustomerAsync(subscriber, customerReference, cancellationToken);
                // A competing request may have created the customer, and a subscription with it: look again.
                existing = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
                if (existing.Count > 0)
                {
                    continue;
                }
            }

            var reference = BillingReferences.ForNextSubscription(customerReference, plan.Handle, existing);
            try
            {
                var created = await _billing.CreateSubscriptionAsync(customerId.Value, plan.Handle, reference, cancellationToken);
                _logger.LogInformation("Created subscription {SubscriptionId} ({Reference}) in state {State}", created.Id, reference, created.State);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingException ex) when (ex is BillingRejectedException or BillingConflictException or BillingOutcomeUnknownException)
            {
                // Either the plan was genuinely refused, or a subscription with this reference already exists.
                var found = await ReconcileAsync(ex, () => _billing.FindSubscriptionAsync(reference, cancellationToken), cancellationToken);
                if (found is null)
                {
                    throw;
                }

                _logger.LogInformation("Reconciled subscription {SubscriptionId} ({Reference}) in state {State}", found.Id, reference, found.State);
                if (!found.HasEnded)
                {
                    return new SubscribeResult(found, Created: ex is BillingOutcomeUnknownException);
                }

                // The reference belongs to an ended subscription the listing had not shown; move past it.
                if (attempt == MAX_CREATE_ATTEMPTS)
                {
                    throw;
                }
            }
        }
    }

    private async Task<long> CreateCustomerAsync(Subscriber subscriber, string customerReference, CancellationToken cancellationToken)
    {
        try
        {
            var customerId = await _billing.CreateCustomerAsync(subscriber, customerReference, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId} ({Reference})", customerId, customerReference);
            return customerId;
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingConflictException or BillingOutcomeUnknownException)
        {
            var found = await ReconcileAsync(ex, () => _billing.FindCustomerIdAsync(customerReference, cancellationToken), cancellationToken);
            if (found is null)
            {
                throw;
            }

            return found.Value;
        }
    }

    /// <summary>
    /// Looks for the record a failed create may have left behind. After a rejection the answer is already
    /// settled, so one look suffices; otherwise the competing request may still be in progress.
    /// </summary>
    private static async Task<T?> ReconcileAsync<T>(BillingException failure, Func<Task<T?>> find, CancellationToken cancellationToken)
    {
        var delays = failure is BillingRejectedException ? _reconcileDelays.Take(1) : _reconcileDelays;
        foreach (var delay in delays)
        {
            await Task.Delay(delay, cancellationToken);
            if (await find() is { } found)
            {
                return found;
            }
        }

        return default;
    }

    private async Task<Subscriber> GetSubscriberAsync(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriberNotFoundException();
        }

        return await _subscribers.FindByUserNameAsync(userName) ?? throw new SubscriberNotFoundException();
    }
}
