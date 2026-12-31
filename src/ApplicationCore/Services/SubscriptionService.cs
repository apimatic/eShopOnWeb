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
/// Subscribing is made idempotent by the billing system itself: customers and subscriptions are created under
/// references that are computed from the shopper and plan, and the billing system refuses to use a reference
/// twice. Concurrent requests therefore cannot create duplicates, even across several instances of this app.
/// Whoever loses such a race reads back what the winner created.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int ReadBackAttempts = 3;
    private static readonly TimeSpan ReadBackDelay = TimeSpan.FromMilliseconds(300);

    private const int SettleAttempts = 10;
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(500);

    private readonly IBillingGateway _billingGateway;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway, IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _billingGateway.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        var customerId = await _billingGateway.FindCustomerAsync(subscriber.BillingReference, cancellationToken);
        return customerId is null
            ? Array.Empty<PlanSubscription>()
            : await _billingGateway.ListSubscriptionsAsync(customerId.Value, cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // Only plans we offer can be bought, not just any product that exists in the billing system.
        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => p.Handle == planHandle)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        // The billing system does not enforce this for the invoiced subscriptions we create, so we have to.
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException($"The plan '{plan.Handle}' requires a payment method, which is not supported yet.");
        }

        var customerId = await EnsureCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId, cancellationToken);

        var current = subscriptions.FirstOrDefault(s => s.PlanHandle == plan.Handle && !s.HasEnded);
        if (current is not null)
        {
            var settled = await WaitUntilCreatedAsync(current, cancellationToken)
                ?? throw new BillingUnavailableException("A concurrent request to create the subscription did not succeed.");
            return new SubscribeResult(settled, Created: false);
        }

        var reference = NextSubscriptionReference(subscriber, plan, subscriptions);
        return await CreateSubscriptionAsync(customerId, plan, reference, cancellationToken);
    }

    private async Task<long> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = subscriber.BillingReference;
        var existing = await _billingGateway.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing.Value;
        }

        try
        {
            return await _billingGateway.CreateCustomerAsync(subscriber, cancellationToken);
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            _logger.LogWarning("Creating billing customer {0} failed ({1}); checking whether it exists.", reference, ex.Message);

            var winner = await ReadBackAsync(ex, async () => await _billingGateway.FindCustomerAsync(reference, cancellationToken), cancellationToken);
            if (winner is null)
            {
                throw;
            }
            return winner.Value;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(long customerId, SubscriptionPlan plan, string reference, CancellationToken cancellationToken)
    {
        try
        {
            var created = await _billingGateway.CreateSubscriptionAsync(customerId, plan.Handle, reference, cancellationToken);
            _logger.LogInformation("Created subscription {0} ({1}).", created.Id, reference);
            return new SubscribeResult(created, Created: true);
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            _logger.LogWarning("Creating subscription {0} failed ({1}); checking whether it exists.", reference, ex.Message);

            var winner = await ReadBackAsync(ex, () => _billingGateway.FindSubscriptionAsync(reference, cancellationToken), cancellationToken);
            var settled = winner is null ? null : await WaitUntilCreatedAsync(winner, cancellationToken);
            if (settled is null)
            {
                throw;
            }
            return new SubscribeResult(settled, Created: false);
        }
    }

    /// <summary>
    /// A subscription another request is creating right now is visible before it is complete: it has no next billing
    /// date yet and can still fail. Give it a moment, so that a double-click gets the same answer as the first click.
    /// </summary>
    /// <returns>Null if the subscription was not created after all.</returns>
    private async Task<PlanSubscription?> WaitUntilCreatedAsync(PlanSubscription subscription, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < SettleAttempts && subscription is { IsBeingCreated: true, Reference: not null }; attempt++)
        {
            await Task.Delay(SettleDelay, cancellationToken);

            var latest = await _billingGateway.FindSubscriptionAsync(subscription.Reference, cancellationToken);
            if (latest is null)
            {
                return null;
            }
            subscription = latest;
        }

        return subscription.HasEnded ? null : subscription;
    }

    /// <summary>
    /// Finds out whether a failed create left a record behind, made either by a concurrent request or by the
    /// failed request itself. A refusal is final and needs one look. After an unknown outcome the record may
    /// still be on its way, so look a few times.
    /// </summary>
    private static async Task<T?> ReadBackAsync<T>(Exception failure, Func<Task<T?>> find, CancellationToken cancellationToken)
    {
        var attempts = failure is BillingUnavailableException ? ReadBackAttempts : 1;
        for (var attempt = 1; ; attempt++)
        {
            var found = await find();
            if (found is not null || attempt == attempts)
            {
                return found;
            }
            await Task.Delay(ReadBackDelay, cancellationToken);
        }
    }

    /// <summary>
    /// References stay taken after a subscription ends, so subscribing again needs a new one. Numbering them keeps
    /// the result predictable: concurrent requests that see the same history arrive at the same reference.
    /// </summary>
    private static string NextSubscriptionReference(Subscriber subscriber, SubscriptionPlan plan, IReadOnlyList<PlanSubscription> history)
    {
        var taken = history.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var number = 1;
        string reference;
        do
        {
            reference = $"{subscriber.BillingReference}-{plan.Handle}-{number++}";
        } while (taken.Contains(reference));

        return reference;
    }
}
