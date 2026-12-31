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
/// Subscription use cases on top of the billing system, which is the only store: nothing is mirrored
/// into the eShopOnWeb databases.
/// </summary>
/// <remarks>
/// A repeated subscribe request cannot create duplicates because:
/// <list type="number">
/// <item>requests for one user run one at a time in this process;</item>
/// <item>existing customers and live subscriptions are looked up before anything is created;</item>
/// <item>customer and subscription references are derived from existing data, so concurrent
/// requests on different instances send the same reference and the billing system accepts only one.</item>
/// </list>
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private readonly IBillingGateway _billing;
    private readonly KeyedAsyncLock _locks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, KeyedAsyncLock locks, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _locks = locks;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);

        return customer is null
            ? Array.Empty<CustomerSubscription>()
            : await _billing.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        // Only plans from the configured catalog can be subscribed to.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        using var _ = await _locks.AcquireAsync(subscriber.Reference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _billing.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        var existing = FindLive(subscriptions, plan.Handle);
        if (existing is not null)
        {
            return new SubscribeResult(existing, Created: false);
        }

        // The billing system would accept an invoiced signup anyway, which would get around the
        // merchant's setting on the plan.
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException(new[]
            {
                $"Plan '{plan.Handle}' requires a payment method, which cannot be collected here."
            });
        }

        var reference = NextReference(customer, plan, subscriptions);
        try
        {
            // Not cancellable: a caller that goes away must not leave the write half observed.
            var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference,
                CancellationToken.None);

            _logger.LogInformation("Created subscription {SubscriptionId} on plan {PlanHandle} for customer {CustomerId}.",
                created.Id, plan.Handle, customer.Id);

            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex)
        {
            // Another instance may have won the race, or the write succeeded and only the response was lost.
            var current = await TryReadAsync(
                () => _billing.ListCustomerSubscriptionsAsync(customer.Id, CancellationToken.None));
            var winner = current is null ? null : FindLive(current, plan.Handle);
            if (winner is null) throw;

            _logger.LogWarning("Creating a subscription for customer {CustomerId} failed ({Reason}) but subscription {SubscriptionId} exists.",
                customer.Id, ex.Message, winner.Id);

            return new SubscribeResult(winner, Created: false);
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (customer is not null) return customer;

        try
        {
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (BillingException)
        {
            // The reference is unique, so a lost race or a lost response shows up here.
            customer = await TryReadAsync(
                () => _billing.FindCustomerByReferenceAsync(subscriber.Reference, CancellationToken.None));
            if (customer is null) throw;

            return customer;
        }
    }

    /// <summary>
    /// Reads during failure recovery. If the read fails too, the original error is the one to report.
    /// </summary>
    private async Task<T?> TryReadAsync<T>(Func<Task<T>> read) where T : class?
    {
        try
        {
            return await read();
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Could not read billing data while recovering from a failed write: {Reason}", ex.Message);
            return null;
        }
    }

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, string planHandle)
        => subscriptions.FirstOrDefault(s => s.IsLive &&
            string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The first unused reference for this customer and plan. Ended subscriptions keep their reference,
    /// so subscribing again after a cancellation moves on to the next number.
    /// </summary>
    private static string NextReference(BillingCustomer customer, SubscriptionPlan plan,
        IReadOnlyList<CustomerSubscription> subscriptions)
    {
        var used = subscriptions.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Starting at the number already held on this plan keeps the sequence advancing even for
        // subscriptions whose reference is not reported back.
        var sequence = subscriptions.Count(s => string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));
        string reference;
        do
        {
            reference = $"eshoponweb:{customer.Id}:{plan.Handle}:{sequence++}";
        }
        while (used.Contains(reference));

        return reference;
    }
}
