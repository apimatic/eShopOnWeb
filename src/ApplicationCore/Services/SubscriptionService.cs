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
/// Keeps no state of its own. Customers and subscriptions are created under references derived from
/// the shopper and the plan, and the billing system accepts each reference only once. That makes
/// subscribing idempotent across double-clicks, retries, restarts and multiple instances of the app.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    // Signups take the billing system a few seconds.
    private const int MAX_PENDING_CHECKS = 10;
    private static readonly TimeSpan _pendingCheckInterval = TimeSpan.FromMilliseconds(500);

    private readonly IBillingGateway _billingGateway;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway, IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        return _billingGateway.ListPlansAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(Shopper shopper, CancellationToken cancellationToken = default)
    {
        var customerId = await _billingGateway.FindCustomerAsync(GetCustomerReference(shopper), cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // Only plans from the configured catalog are for sale, whatever else the billing site contains.
        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => p.Handle == planHandle)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerReference = GetCustomerReference(shopper);
        var customerId = await _billingGateway.FindCustomerAsync(customerReference, cancellationToken);
        var subscriptions = customerId is null
            ? Array.Empty<BillingSubscription>()
            : await _billingGateway.ListSubscriptionsAsync(customerId.Value, cancellationToken);

        var current = subscriptions.FirstOrDefault(s => IsCurrentSubscriptionTo(plan, s));
        if (current is not null)
        {
            return new SubscribeResult(await WaitForSignupAsync(current, cancellationToken), Created: false);
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException($"The plan '{plan.Handle}' requires a payment method, which cannot be provided here.");
        }

        customerId ??= await EnsureCustomerAsync(customerReference, shopper, cancellationToken);

        return await CreateSubscriptionAsync(customerId.Value, plan, GetFreeSubscriptionReference(customerReference, plan, subscriptions), cancellationToken);
    }

    private async Task<long> EnsureCustomerAsync(string customerReference, Shopper shopper, CancellationToken cancellationToken)
    {
        try
        {
            return await _billingGateway.CreateCustomerAsync(customerReference, shopper, cancellationToken);
        }
        catch (BillingException ex) when (MayHaveBeenCreated(ex))
        {
            var customerId = await _billingGateway.FindCustomerAsync(customerReference, cancellationToken);
            if (customerId is null)
            {
                throw;
            }

            _logger.LogInformation("Recovered billing customer {0} after a failed create: {1}", customerId, ex.Message);
            return customerId.Value;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(long customerId, SubscriptionPlan plan, string subscriptionReference, CancellationToken cancellationToken)
    {
        try
        {
            var subscription = await _billingGateway.CreateSubscriptionAsync(customerId, plan.Handle, subscriptionReference, cancellationToken);
            _logger.LogInformation("Created subscription {0} to plan {1} for billing customer {2}", subscription.Id, plan.Handle, customerId);
            return new SubscribeResult(subscription, Created: true);
        }
        catch (BillingException ex) when (MayHaveBeenCreated(ex))
        {
            var subscription = await _billingGateway.FindSubscriptionAsync(subscriptionReference, cancellationToken);
            if (subscription is null || !IsCurrentSubscriptionTo(plan, subscription))
            {
                throw;
            }

            _logger.LogInformation("Recovered subscription {0} after a failed create: {1}", subscription.Id, ex.Message);
            return new SubscribeResult(await WaitForSignupAsync(subscription, cancellationToken), Created: false);
        }
    }

    /// <summary>
    /// A subscription found while a concurrent request is creating it has no billing date yet, and its signup
    /// can still fail. Waits for the outcome, but not forever: a signup that stays pending is returned as such.
    /// </summary>
    private async Task<BillingSubscription> WaitForSignupAsync(BillingSubscription subscription, CancellationToken cancellationToken)
    {
        for (var check = 0; check < MAX_PENDING_CHECKS && subscription is { IsPending: true, Reference: not null }; check++)
        {
            await Task.Delay(_pendingCheckInterval, cancellationToken);
            subscription = await _billingGateway.FindSubscriptionAsync(subscription.Reference, cancellationToken)
                ?? throw new BillingUnavailableException($"The signup for subscription {subscription.Id} did not succeed.");
        }

        return subscription;
    }

    /// <summary>
    /// A rejection can mean a concurrent request took the reference first, and after an outage or a timeout
    /// the record may exist even though we never saw the response. Looking the reference up settles both.
    /// </summary>
    private static bool MayHaveBeenCreated(BillingException ex) => ex is BillingRejectedException or BillingUnavailableException;

    private static bool IsCurrentSubscriptionTo(SubscriptionPlan plan, BillingSubscription subscription)
    {
        return subscription.PlanHandle == plan.Handle && !subscription.HasEnded;
    }

    /// <summary>
    /// The prefix keeps eShopOnWeb's customers apart from those of other applications on the same billing site.
    /// </summary>
    private static string GetCustomerReference(Shopper shopper) => $"eshop:{shopper.UserName.ToLowerInvariant()}";

    /// <summary>
    /// Ended subscriptions hold on to their reference, so re-subscribing takes the next free number.
    /// Concurrent requests see the same subscriptions and so compete for the same reference.
    /// </summary>
    private static string GetFreeSubscriptionReference(string customerReference, SubscriptionPlan plan, IEnumerable<BillingSubscription> subscriptions)
    {
        var taken = subscriptions.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var firstReference = $"{customerReference}:{plan.Handle}";
        var reference = firstReference;
        for (var number = 2; taken.Contains(reference); number++)
        {
            reference = $"{firstReference}:{number}";
        }

        return reference;
    }
}
