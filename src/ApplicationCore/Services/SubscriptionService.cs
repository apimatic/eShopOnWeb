using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscribes shoppers to plans held in the billing system of record.
/// </summary>
/// <remarks>
/// Idempotency rests on deterministic references that the billing system enforces as unique, so it holds
/// across application instances and restarts. A failed create is followed by a read-back, because it may mean
/// that a concurrent request won, or that the create went through but its response was lost.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const int ReadBackAttempts = 5;
    private static readonly TimeSpan _readBackDelay = TimeSpan.FromMilliseconds(500);

    // Queues double-clicks that reach the same instance so they don't race each other to the billing system.
    // Striped by user to keep it bounded; correctness does not depend on it.
    private static readonly SemaphoreSlim[] _userLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billingGateway;
    private readonly ISubscriberDirectory _subscriberDirectory;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway,
        ISubscriberDirectory subscriberDirectory,
        IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _subscriberDirectory = subscriberDirectory;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _billingGateway.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string? userName,
        CancellationToken cancellationToken = default)
    {
        var subscriber = await GetSubscriberAsync(userName);
        var customerId = await _billingGateway.FindCustomerIdAsync(subscriber.BillingReference, cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string? userName, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var subscriber = await GetSubscriberAsync(userName);
        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var userLock = _userLocks[(uint)subscriber.BillingReference.GetHashCode() % _userLocks.Length];
        await userLock.WaitAsync(cancellationToken);
        try
        {
            return await SubscribeAsync(subscriber, plan, cancellationToken);
        }
        finally
        {
            userLock.Release();
        }
    }

    private async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, SubscriptionPlan plan,
        CancellationToken cancellationToken)
    {
        var customerId = await _billingGateway.FindCustomerIdAsync(subscriber.BillingReference, cancellationToken);

        var planSubscriptions = customerId is null
            ? new List<CustomerSubscription>()
            : await ListPlanSubscriptionsAsync(customerId.Value, plan, cancellationToken);

        var existing = Current(planSubscriptions);
        if (existing is not null)
        {
            _logger.LogInformation("Customer {CustomerReference} already holds subscription {SubscriptionId} to plan {PlanHandle}",
                subscriber.BillingReference, existing.Id, plan.Handle);
            return new SubscribeResult(existing, Created: false);
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        customerId ??= await CreateCustomerAsync(subscriber, cancellationToken);
        return await CreateSubscriptionAsync(customerId.Value, subscriber, plan, planSubscriptions, cancellationToken);
    }

    private async Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        try
        {
            var customerId = await _billingGateway.CreateCustomerAsync(subscriber, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId} with reference {CustomerReference}",
                customerId, subscriber.BillingReference);
            return customerId;
        }
        catch (BillingException ex) when (IsRecoverable(ex))
        {
            var customerId = await _billingGateway.FindCustomerIdAsync(subscriber.BillingReference, cancellationToken);
            if (customerId is null) throw;
            return customerId.Value;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(long customerId, Subscriber subscriber, SubscriptionPlan plan,
        IReadOnlyCollection<CustomerSubscription> endedSubscriptions, CancellationToken cancellationToken)
    {
        var reference = SubscriptionReference(subscriber, plan, endedSubscriptions);
        try
        {
            var subscription = await _billingGateway.CreateSubscriptionAsync(customerId, plan.Handle, reference, cancellationToken);
            _logger.LogInformation("Created subscription {SubscriptionId} with reference {SubscriptionReference}",
                subscription.Id, reference);
            return new SubscribeResult(subscription, Created: true);
        }
        catch (BillingException ex) when (IsRecoverable(ex))
        {
            _logger.LogWarning("Creating subscription {SubscriptionReference} did not succeed, checking whether it exists: {Reason}",
                reference, ex.Message);

            var subscription = await ReadBackAsync(customerId, plan, ex, cancellationToken);
            if (subscription is null) throw;
            return new SubscribeResult(subscription, Created: false);
        }
    }

    /// <summary>
    /// Looks for the subscription after a failed create. When the reference was reported as taken, a concurrent request
    /// is creating the subscription right now, so it is given a moment to appear and leave the transient pending state.
    /// </summary>
    private async Task<CustomerSubscription?> ReadBackAsync(long customerId, SubscriptionPlan plan, BillingException failure,
        CancellationToken cancellationToken)
    {
        var referenceTaken = failure is BillingRejectedException &&
            failure.Message.Contains("reference", StringComparison.OrdinalIgnoreCase);

        for (var attempt = 1; ; attempt++)
        {
            var subscription = Current(await ListPlanSubscriptionsAsync(customerId, plan, cancellationToken));
            var settled = subscription is not null && subscription.State != CustomerSubscription.PendingState;
            if (settled || !referenceTaken || attempt == ReadBackAttempts)
            {
                return subscription;
            }

            await Task.Delay(_readBackDelay, cancellationToken);
        }
    }

    private async Task<List<CustomerSubscription>> ListPlanSubscriptionsAsync(long customerId, SubscriptionPlan plan,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions
            .Where(s => string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static CustomerSubscription? Current(IEnumerable<CustomerSubscription> subscriptions)
        => subscriptions.Where(s => !s.HasEnded).MaxBy(s => s.Id);

    /// <summary>
    /// Concurrent attempts must arrive at the same reference, while subscribing again after a cancellation needs a
    /// new one because ended subscriptions keep theirs. Chaining on the last ended subscription satisfies both.
    /// </summary>
    private static string SubscriptionReference(Subscriber subscriber, SubscriptionPlan plan,
        IReadOnlyCollection<CustomerSubscription> endedSubscriptions)
    {
        var reference = $"{subscriber.BillingReference}:{plan.Handle}";
        return endedSubscriptions.Count == 0 ? reference : $"{reference}:after-{endedSubscriptions.Max(s => s.Id)}";
    }

    private static bool IsRecoverable(BillingException exception)
        => exception is BillingRejectedException or BillingUnavailableException;

    private async Task<Subscriber> GetSubscriberAsync(string? userName)
    {
        var subscriber = string.IsNullOrWhiteSpace(userName) ? null : await _subscriberDirectory.FindAsync(userName);
        return subscriber ?? throw new SubscriberNotFoundException();
    }
}
