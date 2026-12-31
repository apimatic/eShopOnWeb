using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscription use cases. Nothing is stored locally: the billing system is queried by reference, and
/// its refusal to accept a reference twice is what prevents duplicates across instances. The in-process
/// lock only spares the common double-click a round of rejected writes.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxCreateAttempts = 3;

    // A write that failed ambiguously may still be completing, so look more than once.
    private static readonly TimeSpan[] DefaultReconcileDelays =
        { TimeSpan.Zero, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2) };

    private readonly IBillingGateway _billing;
    private readonly KeyedAsyncLock _locks;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly IReadOnlyList<TimeSpan> _reconcileDelays;

    public SubscriptionService(IBillingGateway billing,
        KeyedAsyncLock locks,
        IAppLogger<SubscriptionService> logger,
        IReadOnlyList<TimeSpan>? reconcileDelays = null)
    {
        _billing = billing;
        _locks = locks;
        _logger = logger;
        _reconcileDelays = reconcileDelays ?? DefaultReconcileDelays;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber);

        var customer = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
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
        Guard.Against.Null(subscriber);
        Guard.Against.NullOrWhiteSpace(planHandle);

        // Checked before anything is written, so a bad request never leaves a customer behind.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException(
                $"Plan '{plan.Handle}' requires a payment method, which cannot be captured here.");
        }

        using var _ = await _locks.AcquireAsync(subscriber.Reference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
        return await EnsureSubscriptionAsync(customer, plan, cancellationToken);
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var existing = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            // Writes are not tied to the request: abandoning one midway leaves its outcome unknown.
            var created = await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
            _logger.LogInformation("Created billing customer {CustomerId}.", created.Id);
            return created;
        }
        catch (BillingException ex) when (MayAlreadyExist(ex))
        {
            var winner = await ReconcileAsync(
                () => _billing.FindCustomerByReferenceAsync(subscriber.Reference, CancellationToken.None));
            if (winner is null)
            {
                throw;
            }

            _logger.LogWarning("Billing customer {CustomerId} already existed after a failed create.", winner.Id);
            return winner;
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

            var held = subscriptions.FirstOrDefault(s => !s.IsEnded && IsForPlan(s, plan));
            if (held is not null)
            {
                return new SubscribeResult(held, Created: false);
            }

            var reference = NextReference(customer, plan, subscriptions, attempt);
            try
            {
                var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference,
                    CancellationToken.None);
                _logger.LogInformation("Created subscription {SubscriptionId} for customer {CustomerId}.",
                    created.Id, customer.Id);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingException ex) when (MayAlreadyExist(ex))
            {
                var winner = await ReconcileAsync(
                    () => _billing.FindSubscriptionByReferenceAsync(reference, CancellationToken.None));

                if (winner is not null && winner.CustomerId == customer.Id && !winner.IsEnded && IsForPlan(winner, plan))
                {
                    _logger.LogWarning("Subscription {SubscriptionId} already existed after a failed create.",
                        winner.Id);
                    return new SubscribeResult(winner, Created: false);
                }

                // Only a taken reference is safe to retry: it proves this attempt created nothing.
                if (ex is not BillingRejectedException || attempt + 1 >= MaxCreateAttempts)
                {
                    throw;
                }
            }
        }
    }

    private static bool MayAlreadyExist(BillingException exception) =>
        exception is BillingUnavailableException or BillingRejectedException { IsDuplicateReference: true };

    private static bool IsForPlan(CustomerSubscription subscription, SubscriptionPlan plan) =>
        string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// References stay taken after a subscription ends, so each new one gets the next sequence number.
    /// Concurrent callers see the same history, compute the same reference, and only one can win.
    /// </summary>
    private static string NextReference(BillingCustomer customer, SubscriptionPlan plan,
        IReadOnlyList<CustomerSubscription> subscriptions, int skip)
    {
        var prefix = $"{customer.Reference}:{plan.Handle}:";

        var highest = subscriptions
            .Select(s => s.Reference)
            .Where(r => r is not null && r.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(r => int.TryParse(r!.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture,
                out var sequence) ? sequence : 0)
            .DefaultIfEmpty(0)
            .Max();

        return prefix + (highest + 1 + skip).ToString(CultureInfo.InvariantCulture);
    }

    private async Task<T?> ReconcileAsync<T>(Func<Task<T?>> find) where T : class
    {
        foreach (var delay in _reconcileDelays)
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay);
            }

            try
            {
                var found = await find();
                if (found is not null)
                {
                    return found;
                }
            }
            catch (BillingException ex)
            {
                _logger.LogWarning("Could not reconcile a failed billing write: {Reason}", ex.Message);
            }
        }

        return null;
    }
}
