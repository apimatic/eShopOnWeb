using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Orchestrates subscribing. Nothing is stored locally: the billing system is the system of record and
/// is found again from the subscriber's reference, so restarts and multiple instances are safe.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int CONFLICT_CHECKS = 3;
    private static readonly TimeSpan _conflictCheckDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _deduplicationWindow = TimeSpan.FromMinutes(2);

    // Serializes subscribe calls per subscriber within this process. A fixed set of locks keeps memory bounded.
    private static readonly SemaphoreSlim[] _locks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billing;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _timeProvider;

    public SubscriptionService(IBillingGateway billing, IAppLogger<SubscriptionService> logger, TimeProvider timeProvider)
    {
        _billing = billing;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string subscriberReference,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerAsync(subscriberReference, cancellationToken);
        if (customer is null) return Array.Empty<CustomerSubscription>();

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        // Only plans of the configured catalog can be bought, never an arbitrary product of the billing site.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(BillingError.PlanNotFound, $"There is no subscription plan '{planHandle}'.");

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingError.Rejected,
                $"Plan '{plan.Handle}' requires a payment method, which cannot be collected here.");
        }

        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(subscriber.Reference) % _locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
            return await EnsureSubscriptionAsync(customer, plan, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customer is not null) return customer;

        try
        {
            // Writes are not tied to the caller's token: abandoning one half way leaves its outcome unknown.
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (BillingException ex) when (ex.Error is BillingError.Rejected or BillingError.Unavailable)
        {
            // The billing system allows one customer per reference, so another instance may have won the race,
            // or our request may have been applied although its response was lost.
            return await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken) ?? throw Rethrow(ex);
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var existing = FindLive(subscriptions, plan);
        if (existing is not null) return new SubscribeResult(existing, Created: false);

        var token = DeduplicationToken(customer, plan, subscriptions.Count(s => s.PlanHandle == plan.Handle));
        try
        {
            var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, token, CancellationToken.None);
            _logger.LogInformation("Created subscription {SubscriptionId} on plan {PlanHandle} for customer {CustomerId}.",
                created.Id, plan.Handle, customer.Id);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex.Error is BillingError.Conflict or BillingError.Unavailable)
        {
            // Either another request with this token got there first, or ours may have gone through.
            // Look before reporting a failure.
            var attempts = ex.Error == BillingError.Conflict ? CONFLICT_CHECKS : 1;
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                if (attempt > 0) await Task.Delay(_conflictCheckDelay, _timeProvider, cancellationToken);

                var found = FindLive(await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken), plan);
                if (found is not null) return new SubscribeResult(found, Created: false);
            }

            _logger.LogWarning("Could not confirm a subscription to {PlanHandle} for customer {CustomerId}: {Reason}",
                plan.Handle, customer.Id, ex.Message);
            throw Rethrow(ex);
        }
    }

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, SubscriptionPlan plan)
        => subscriptions.FirstOrDefault(s => s.PlanHandle == plan.Handle && !s.HasEnded);

    /// <summary>
    /// Identical for concurrent attempts, including those on other instances. It changes after a subscription is
    /// created (so re-subscribing after a cancellation works) and with time, because the billing system also
    /// remembers tokens of requests it rejected.
    /// </summary>
    private string DeduplicationToken(BillingCustomer customer, SubscriptionPlan plan, int earlierSubscriptions)
    {
        var window = _timeProvider.GetUtcNow().UtcTicks / _deduplicationWindow.Ticks;
        var source = $"subscribe|{customer.Id}|{plan.Handle}|{earlierSubscriptions}|{window}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
    }

    private static BillingException Rethrow(BillingException ex) => ex.Error == BillingError.Conflict
        ? new BillingException(BillingError.Conflict,
            "This subscription was requested moments ago and has not appeared yet. "
            + "Check your subscriptions, or try again in a few minutes.", ex)
        : new BillingException(ex.Error, ex.Message, ex);
}
