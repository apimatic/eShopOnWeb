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
/// Enrolls shoppers in recurring plans. The billing system is the only store: customers and subscriptions are
/// found through references derived from the user and plan, and the billing system's refusal to accept the same
/// reference twice is what rules out duplicates across application instances. The lock covers the ordinary
/// double-click within one instance without relying on that refusal.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxCreateAttempts = 3;

    // How long to wait for a record another instance is creating at this moment to become readable.
    private static readonly TimeSpan[] _lookupDelays =
    {
        TimeSpan.Zero, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)
    };

    private readonly IBillingGateway _gateway;
    private readonly KeyedLock _subscriberLock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway gateway, KeyedLock subscriberLock, IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _subscriberLock = subscriberLock;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _gateway.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var customer = await _gateway.FindCustomerAsync(subscriber.BillingReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _gateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        using var _ = await _subscriberLock.AcquireAsync(subscriber.BillingReference, cancellationToken);

        var plansTask = _gateway.ListPlansAsync(cancellationToken);
        var customerTask = _gateway.FindCustomerAsync(subscriber.BillingReference, cancellationToken);
        await Task.WhenAll(plansTask, customerTask);

        var plan = (await plansTask).FirstOrDefault(p => IsSamePlan(p.Handle, planHandle.Trim()))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);
        var customer = await customerTask;

        var history = customer is null
            ? Array.Empty<CustomerSubscription>()
            : (await _gateway.ListSubscriptionsAsync(customer.Id, cancellationToken))
                .Where(s => IsSamePlan(s.PlanHandle, plan.Handle))
                .ToArray();

        var current = history.FirstOrDefault(s => !s.HasEnded);
        if (current is not null)
        {
            return new SubscribeResult(current, Created: false);
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRequestRejectedException(
                $"Plan '{plan.Handle}' requires a payment method, which cannot be provided through this API.");
        }

        customer ??= await EnsureCustomerAsync(subscriber, cancellationToken);
        return await CreateSubscriptionAsync(subscriber, customer, plan, history.MaxBy(s => s.Id), cancellationToken);
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        try
        {
            var customer = await _gateway.CreateCustomerAsync(subscriber, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId} with reference {Reference}", customer.Id, customer.Reference);
            return customer;
        }
        catch (Exception ex) when (MayExist(ex))
        {
            return await RecoverAsync(ex, ct => _gateway.FindCustomerAsync(subscriber.BillingReference, ct), cancellationToken);
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(Subscriber subscriber, BillingCustomer customer,
        SubscriptionPlan plan, CustomerSubscription? previous, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaxCreateAttempts; attempt++)
        {
            // Ended subscriptions keep their reference, so each re-subscription is named after the one it follows.
            // Concurrent requests see the same predecessor and therefore compete for the same reference.
            var reference = $"{subscriber.BillingReference}:{plan.Handle}";
            if (previous is not null)
            {
                reference += $":after-{previous.Id}";
            }

            CustomerSubscription subscription;
            bool created;
            try
            {
                subscription = await _gateway.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, cancellationToken);
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for billing customer {CustomerId}",
                    subscription.Id, plan.Handle, customer.Id);
                return new SubscribeResult(subscription, Created: true);
            }
            catch (Exception ex) when (MayExist(ex))
            {
                subscription = await RecoverAsync(ex, ct => _gateway.FindSubscriptionAsync(reference, ct), cancellationToken);
                // If only the response was lost, the subscription is the one this call created.
                created = ex is BillingUnavailableException;
            }

            if (!subscription.HasEnded)
            {
                return new SubscribeResult(subscription, created);
            }

            previous = subscription;
        }

        throw new BillingUnavailableException();
    }

    private static bool MayExist(Exception exception) =>
        exception is BillingUnavailableException or BillingRequestRejectedException { IsReferenceTaken: true };

    /// <summary>
    /// Settles a create call that did not report success although the record may exist: either someone else
    /// created it first, or the response was lost.
    /// </summary>
    private async Task<T> RecoverAsync<T>(Exception createFailure, Func<CancellationToken, Task<T?>> find, CancellationToken cancellationToken)
        where T : class
    {
        _logger.LogWarning("Billing create call did not succeed ({Reason}); looking for the record", createFailure.Message);

        foreach (var delay in _lookupDelays)
        {
            await Task.Delay(delay, cancellationToken);
            try
            {
                if (await find(cancellationToken) is { } record)
                {
                    return record;
                }
            }
            catch (BillingUnavailableException)
            {
                break;
            }
        }

        // Nothing found. The references are deterministic, so the caller can safely try again.
        throw createFailure as BillingUnavailableException ?? new BillingUnavailableException(innerException: createFailure);
    }

    private static bool IsSamePlan(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
