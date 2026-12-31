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
/// Subscribes users to plans. Nothing is stored locally: the billing system is the system of record,
/// and its unique references are what make subscribing idempotent, including across app instances.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int DuplicateLookupAttempts = 5;
    private const int SettleAttempts = 20;
    private static readonly TimeSpan LookupDelay = TimeSpan.FromMilliseconds(400);

    private readonly IBillingGateway _billing;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken);

        return customer is null
            ? Array.Empty<Subscription>()
            : await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // Checking against the plans on offer stops callers signing up to unrelated products on the same site.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new PlanNotFoundException(planHandle);

        var customerId = (await EnsureCustomerAsync(subscriber, cancellationToken)).Id;
        var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);

        var current = subscriptions.FirstOrDefault(s => !s.HasEnded && s.IsForPlan(plan));
        if (current is not null)
        {
            return new SubscribeResult(await WaitUntilCreatedAsync(current, cancellationToken), Created: false);
        }

        // The billing system would allow this for invoiced customers, going against how the plan was set up.
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException(new[] { $"Plan '{plan.Handle}' requires a payment method, which is not supported yet." });
        }

        var reference = NextReference(customerId, plan, subscriptions);
        var (subscription, created) = await CreateOnceAsync(
            () => _billing.CreateSubscriptionAsync(customerId, plan.Handle, reference, cancellationToken),
            () => _billing.FindSubscriptionAsync(reference, cancellationToken),
            cancellationToken);

        subscription = await WaitUntilCreatedAsync(subscription, cancellationToken);

        _logger.LogInformation("Subscription {SubscriptionId} to plan {PlanHandle} for billing customer {CustomerId}: {Outcome}",
            subscription.Id, plan.Handle, customerId, created ? "created" : "already existed");

        return new SubscribeResult(subscription, created);
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var existing = await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (customer, _) = await CreateOnceAsync(
            () => _billing.CreateCustomerAsync(subscriber, cancellationToken),
            () => _billing.FindCustomerAsync(subscriber.Reference, cancellationToken),
            cancellationToken);

        return customer;
    }

    /// <summary>
    /// Simultaneous requests see the same history and so pick the same reference, letting only one succeed.
    /// References stay taken after a subscription ends, hence the counter for signing up again.
    /// </summary>
    private static string NextReference(long customerId, SubscriptionPlan plan, IReadOnlyList<Subscription> subscriptions)
    {
        var used = subscriptions.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return Enumerable.Range(1, subscriptions.Count + 1)
            .Select(n => $"{customerId}:{plan.Handle}:{n}")
            .First(reference => !used.Contains(reference));
    }

    /// <summary>
    /// A subscription being created by a concurrent request is visible before it has a final state and billing
    /// date. Waits for those, within reason, so that every caller is told the same thing.
    /// </summary>
    private async Task<Subscription> WaitUntilCreatedAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < SettleAttempts && subscription is { IsBeingCreated: true, Reference: not null }; attempt++)
        {
            await Task.Delay(LookupDelay, cancellationToken);
            subscription = await _billing.FindSubscriptionAsync(subscription.Reference, cancellationToken) ?? subscription;
        }

        return subscription;
    }

    /// <summary>
    /// Creates a record with a unique reference. If the attempt is refused, or its outcome is unknown,
    /// looks for the record by reference before giving up: a concurrent or timed-out request may have made it.
    /// </summary>
    private async Task<(T Record, bool Created)> CreateOnceAsync<T>(Func<Task<T>> create, Func<Task<T?>> find, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return (await create(), true);
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException { IsTransient: true })
        {
            _logger.LogWarning("Billing create request did not succeed ({Reason}); checking for an existing record", ex.Message);

            // A duplicate is known to exist but may not be readable until the request creating it completes.
            var attempts = ex is BillingRejectedException { IsDuplicateReference: false } ? 1 : DuplicateLookupAttempts;
            for (var attempt = 1; ; attempt++)
            {
                if (await find() is { } existing)
                {
                    return (existing, false);
                }

                if (attempt == attempts)
                {
                    throw;
                }

                await Task.Delay(LookupDelay, cancellationToken);
            }
        }
    }
}
