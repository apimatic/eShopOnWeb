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

public class SubscriptionService : ISubscriptionService
{
    private const string PendingState = "pending";
    private const int ConflictLookupAttempts = 6;
    private static readonly TimeSpan _conflictLookupDelay = TimeSpan.FromMilliseconds(500);

    // Handles double-clicks that reach the same instance without bothering the billing system. Across
    // instances, the uniqueness of billing references is what prevents duplicates. Users may share a
    // stripe, which costs them a short wait at worst.
    private static readonly SemaphoreSlim[] _enrollmentLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billing;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.Price).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var customerId = await _billing.FindCustomerAsync(BillingReferences.ForCustomer(userName), cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions.OrderBy(s => s.HasEnded).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(shopper, nameof(shopper));
        Guard.Against.NullOrWhiteSpace(shopper.UserName, nameof(shopper.UserName));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var customerReference = BillingReferences.ForCustomer(shopper.UserName);
        var enrollmentLock = _enrollmentLocks[(uint)customerReference.GetHashCode() % (uint)_enrollmentLocks.Length];

        await enrollmentLock.WaitAsync(cancellationToken);
        try
        {
            return await EnrollAsync(shopper, customerReference, planHandle, cancellationToken);
        }
        finally
        {
            enrollmentLock.Release();
        }
    }

    private async Task<SubscribeResult> EnrollAsync(Shopper shopper, string customerReference, string planHandle,
        CancellationToken cancellationToken)
    {
        var plansTask = _billing.ListPlansAsync(cancellationToken);
        var customerTask = _billing.FindCustomerAsync(customerReference, cancellationToken);
        await Task.WhenAll(plansTask, customerTask);

        // Only plans we offer can be subscribed to, even though the billing site may hold others.
        var plan = (await plansTask).FirstOrDefault(p => p.Handle == planHandle)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerId = await customerTask;
        IReadOnlyList<CustomerSubscription> existing = Array.Empty<CustomerSubscription>();
        if (customerId is not null)
        {
            existing = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
            var current = existing.FirstOrDefault(s => s.PlanHandle == plan.Handle && !s.HasEnded);
            if (current is not null)
            {
                return new SubscribeResult(await SettleAsync(current, cancellationToken), Created: false);
            }
        }

        // We enroll on invoice-style collection, for which the billing system does not check this itself.
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException(new[]
            {
                $"The plan '{plan.Handle}' requires a payment method, which cannot be provided here."
            });
        }

        customerId ??= await CreateCustomerAsync(customerReference, shopper, cancellationToken);

        var subscriptionReference = BillingReferences.ForNextSubscription(shopper.UserName, plan.Handle, existing);
        return await CreateSubscriptionAsync(subscriptionReference, customerId.Value, plan.Handle, cancellationToken);
    }

    private async Task<long> CreateCustomerAsync(string reference, Shopper shopper, CancellationToken cancellationToken)
    {
        try
        {
            var customerId = await _billing.CreateCustomerAsync(reference, shopper, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId}", customerId);
            return customerId;
        }
        catch (BillingRejectedException)
        {
            // Another request may have claimed the reference between our lookup and this call.
            var winner = await _billing.FindCustomerAsync(reference, cancellationToken);
            if (winner is null)
            {
                throw;
            }

            return winner.Value;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(string reference, long customerId, string planHandle,
        CancellationToken cancellationToken)
    {
        try
        {
            var created = await _billing.CreateSubscriptionAsync(reference, customerId, planHandle, cancellationToken);
            _logger.LogInformation("Created subscription {SubscriptionId} to {PlanHandle} for billing customer {CustomerId}",
                created.Id, planHandle, customerId);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingRejectedException ex)
        {
            // If the reference was taken, a concurrent request won; it may still be completing.
            var referenceTaken = ex.Errors.Any(e => e.Contains("reference", StringComparison.OrdinalIgnoreCase));
            var winner = await FindLiveSubscriptionAsync(reference, referenceTaken ? ConflictLookupAttempts : 1, cancellationToken);
            if (winner is not null)
            {
                return new SubscribeResult(winner, Created: false);
            }

            if (referenceTaken)
            {
                throw new BillingUnavailableException($"Subscription reference {reference} is taken but could not be resolved.", ex);
            }

            throw;
        }
        catch (BillingUnavailableException ex)
        {
            // The outcome is unknown, e.g. a timeout after the enrollment was processed.
            _logger.LogWarning("Creating subscription {Reference} did not complete ({Reason}); checking whether it exists",
                reference, ex.Message);
            var created = await FindLiveSubscriptionAsync(reference, attempts: 1, cancellationToken);
            if (created is null)
            {
                throw;
            }

            return new SubscribeResult(created, Created: true);
        }
    }

    /// <summary>
    /// A subscription another request is still creating has no billing dates yet, so give it a moment.
    /// </summary>
    private async Task<CustomerSubscription> SettleAsync(CustomerSubscription subscription, CancellationToken cancellationToken)
    {
        if (subscription.State != PendingState || subscription.Reference is null)
        {
            return subscription;
        }

        return await FindLiveSubscriptionAsync(subscription.Reference, ConflictLookupAttempts, cancellationToken)
            ?? throw new BillingUnavailableException($"Subscription {subscription.Id} was being created but did not succeed.");
    }

    private async Task<CustomerSubscription?> FindLiveSubscriptionAsync(string reference, int attempts,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var subscription = await _billing.FindSubscriptionAsync(reference, cancellationToken);
            if (subscription is { HasEnded: false } && (subscription.State != PendingState || attempt >= attempts))
            {
                return subscription;
            }

            if (attempt >= attempts)
            {
                return null;
            }

            await Task.Delay(_conflictLookupDelay, cancellationToken);
        }
    }
}
