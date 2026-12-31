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
/// Orchestrates subscribing on top of the billing system, which stays the only store of customers and
/// subscriptions. Idempotency rests on references derived from the user and plan: the billing system enforces
/// their uniqueness, so duplicates are impossible even across processes and restarts, without local state.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string REFERENCE_PREFIX = "eshopweb:";

    private readonly IBillingGateway _billing;
    private readonly ISubscriberDirectory _subscribers;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, ISubscriberDirectory subscribers, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscribers = subscribers;
        _logger = logger;
    }

    /// <summary>
    /// Waits before each attempt to read back a record that a competing request is still creating. The billing
    /// system refuses the losing request seconds before the winning one completes.
    /// </summary>
    public IReadOnlyList<TimeSpan> ReconciliationDelays { get; init; } =
        new[] { 0, 500, 1000, 1500, 2000, 3000 }.Select(ms => TimeSpan.FromMilliseconds(ms)).ToArray();

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _billing.ListPlansAsync(cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var subscriber = await GetSubscriberAsync(userName);
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => p.Handle == planHandle) ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerReference = CustomerReference(subscriber);
        var customerId = await EnsureCustomerAsync(subscriber, customerReference, plan, cancellationToken);

        var planReference = $"{customerReference}/{plan.Handle}";
        var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);
        var existing = subscriptions.FirstOrDefault(s => !s.HasEnded && s.PlanHandle == plan.Handle);
        if (existing != null)
        {
            // Being created right now by a concurrent request: report the outcome rather than the transient state.
            if (IsBeingCreated(existing) && existing.Reference != null)
            {
                existing = await ReadBackSubscriptionAsync(existing.Reference, cancellationToken)
                    ?? throw UnresolvedConflict(innerException: null);
            }

            return new SubscribeResult(existing, Created: false);
        }

        // References are never released, so a new signup after an earlier one ended needs a fresh reference.
        // Anchoring it to the latest earlier subscription keeps it identical for concurrent requests.
        var previousId = subscriptions
            .Where(s => s.PlanHandle == plan.Handle || IsReferenceFor(s.Reference, planReference))
            .Max(s => (long?)s.Id);
        var reference = previousId == null ? planReference : $"{planReference}#{previousId}";

        EnsureNoPaymentMethodNeeded(plan);
        try
        {
            var created = await _billing.CreateSubscriptionAsync(customerId, plan, reference, cancellationToken);
            _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle}", created.Id, plan.Handle);
            return new SubscribeResult(created, Created: true);
        }
        catch (Exception ex) when (MayAlreadyExist(ex))
        {
            var concurrent = await ReadBackSubscriptionAsync(reference, cancellationToken) ?? throw UnresolvedConflict(ex);
            _logger.LogInformation("Subscription {SubscriptionId} to plan {PlanHandle} was already created by another attempt",
                concurrent.Id, plan.Handle);
            return new SubscribeResult(concurrent, Created: false);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var subscriber = await GetSubscriberAsync(userName);
        var customerId = await _billing.FindCustomerIdAsync(CustomerReference(subscriber), cancellationToken);
        if (customerId == null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions.OrderBy(s => s.HasEnded).ThenByDescending(s => s.CreatedAt).ToList();
    }

    private async Task<Subscriber> GetSubscriberAsync(string userName)
        => await _subscribers.FindAsync(userName) ?? throw new SubscriberNotFoundException();

    private async Task<long> EnsureCustomerAsync(Subscriber subscriber, string reference, SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        var customerId = await _billing.FindCustomerIdAsync(reference, cancellationToken);
        if (customerId != null)
        {
            return customerId.Value;
        }

        // Do not register customers for a signup that cannot succeed.
        EnsureNoPaymentMethodNeeded(plan);

        try
        {
            // Accounts hold no personal name, which the billing system requires.
            var firstName = subscriber.Email.Split('@')[0];
            var created = await _billing.CreateCustomerAsync(
                new BillingCustomer(reference, firstName, "(eShopOnWeb)", subscriber.Email), cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId}", created);
            return created;
        }
        catch (Exception ex) when (MayAlreadyExist(ex))
        {
            customerId = await ReadBackAsync(
                () => _billing.FindCustomerIdAsync(reference, cancellationToken), id => id != null, cancellationToken);
            return customerId ?? throw UnresolvedConflict(ex);
        }
    }

    private static void EnsureNoPaymentMethodNeeded(SubscriptionPlan plan)
    {
        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }
    }

    // Keyed by user name, like baskets and orders, because that is the identity carried by the token.
    private static string CustomerReference(Subscriber subscriber) => REFERENCE_PREFIX + subscriber.UserName.ToLowerInvariant();

    private static bool IsReferenceFor(string? reference, string planReference)
        => reference != null && (reference == planReference || reference.StartsWith(planReference + "#", StringComparison.Ordinal));

    // Either the reference is taken, or the response was lost and the write may have been applied.
    private static bool MayAlreadyExist(Exception ex) => ex switch
    {
        BillingRejectedException rejected => rejected.Errors.Any(e => e.Contains("reference", StringComparison.OrdinalIgnoreCase)),
        BillingUnavailableException unavailable => unavailable.IsTransient,
        _ => false
    };

    private static bool IsBeingCreated(CustomerSubscription subscription)
        => string.Equals(subscription.State, "pending", StringComparison.OrdinalIgnoreCase);

    // Asking the shopper to try again is safe: a retry picks up whatever has been created by then.
    private static BillingUnavailableException UnresolvedConflict(Exception? innerException)
        => new("The outcome of a signup could not be determined in time.", isTransient: true, innerException);

    /// <returns>The subscription, or null when it does not exist or its creation failed.</returns>
    private async Task<CustomerSubscription?> ReadBackSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var subscription = await ReadBackAsync(
            () => _billing.FindSubscriptionAsync(reference, cancellationToken), s => s != null && !IsBeingCreated(s), cancellationToken);
        return subscription is { HasEnded: false } ? subscription : null;
    }

    /// <returns>The first value that is ready, or else the last one read.</returns>
    private async Task<T> ReadBackAsync<T>(Func<Task<T>> read, Func<T, bool> isReady, CancellationToken cancellationToken)
    {
        var value = default(T)!;
        foreach (var delay in ReconciliationDelays)
        {
            await Task.Delay(delay, cancellationToken);
            value = await read();
            if (isReady(value))
            {
                break;
            }
        }

        return value;
    }
}
