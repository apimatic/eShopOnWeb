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
/// Sells subscriptions through the billing system, which is the only place they are recorded: nothing is
/// stored locally, so there is no copy to drift out of date.
/// </summary>
/// <remarks>
/// Duplicates are prevented by giving every record a reference derived from what it represents, so that
/// competing requests ask for the same reference and the billing system lets only one through. That holds across
/// restarts and multiple instances of the application. The in-process lock merely spares the billing system the
/// pointless competing requests in the usual double-click case.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxAttempts = 5;

    private static readonly SemaphoreSlim[] _subscriberLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billingGateway;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeSpan _conflictDelay;

    public SubscriptionService(IBillingGateway billingGateway, IAppLogger<SubscriptionService> logger)
        : this(billingGateway, logger, TimeSpan.FromMilliseconds(500))
    {
    }

    public SubscriptionService(IBillingGateway billingGateway, IAppLogger<SubscriptionService> logger, TimeSpan conflictDelay)
    {
        _billingGateway = billingGateway;
        _logger = logger;
        _conflictDelay = conflictDelay;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _billingGateway.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var customerId = await _billingGateway.FindCustomerAsync(CustomerReference(subscriber), cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions.OrderBy(s => s.HasEnded).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var customerReference = CustomerReference(subscriber);
        var subscriberLock = _subscriberLocks[(uint)customerReference.GetHashCode() % _subscriberLocks.Length];

        await subscriberLock.WaitAsync(cancellationToken);
        try
        {
            var findPlans = _billingGateway.ListPlansAsync(cancellationToken);
            var findCustomer = _billingGateway.FindCustomerAsync(customerReference, cancellationToken);
            await Task.WhenAll(findPlans, findCustomer);

            var plan = (await findPlans).FirstOrDefault(p => p.Handle == planHandle)
                ?? throw new SubscriptionPlanNotFoundException(planHandle);

            var customerId = await findCustomer;
            if (customerId is null)
            {
                EnsureCanBeSold(plan);
                customerId = await CreateCustomerAsync(customerReference, subscriber, cancellationToken);
            }

            return await GetOrCreateSubscriptionAsync(customerId.Value, plan, cancellationToken);
        }
        finally
        {
            subscriberLock.Release();
        }
    }

    private async Task<long> CreateCustomerAsync(string reference, Subscriber subscriber, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var customerId = await _billingGateway.CreateCustomerAsync(reference, subscriber, cancellationToken);
                _logger.LogInformation("Created billing customer {CustomerId}", customerId);
                return customerId;
            }
            catch (BillingException ex) when (ex is BillingReferenceConflictException or BillingOutcomeUnknownException)
            {
                var customerId = await _billingGateway.FindCustomerAsync(reference, cancellationToken);
                if (customerId is not null)
                {
                    return customerId.Value;
                }

                await WaitForCompetingRequestAsync(ex, attempt, cancellationToken);
            }
        }
    }

    private async Task<SubscribeResult> GetOrCreateSubscriptionAsync(long customerId, SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        long? lastEndedId = null;
        var created = false;

        for (var attempt = 1; ; attempt++)
        {
            var subscriptions = (await _billingGateway.ListSubscriptionsAsync(customerId, cancellationToken))
                .Where(s => s.PlanHandle == plan.Handle)
                .ToList();

            var current = subscriptions.Where(s => !s.HasEnded).MinBy(s => s.Id);
            if (current is not null)
            {
                if (current.IsBeingCreated && attempt < MaxAttempts)
                {
                    await Task.Delay(_conflictDelay * attempt, cancellationToken);
                    continue;
                }
                return new SubscribeResult(current, created);
            }

            EnsureCanBeSold(plan);

            // An ended subscription keeps its reference forever, so signing up again needs a new one.
            // Deriving it from the subscription being succeeded keeps it the same for competing requests.
            lastEndedId = subscriptions.Select(s => (long?)s.Id).Append(lastEndedId).Max();
            var reference = SubscriptionReference(customerId, plan.Handle, lastEndedId);

            try
            {
                var subscription = await _billingGateway.CreateSubscriptionAsync(reference, customerId, plan.Handle, cancellationToken);
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for billing customer {CustomerId}",
                    subscription.Id, plan.Handle, customerId);
                return new SubscribeResult(subscription, Created: true);
            }
            catch (BillingException ex) when (ex is BillingReferenceConflictException or BillingOutcomeUnknownException)
            {
                var existing = await _billingGateway.FindSubscriptionAsync(reference, cancellationToken);
                if (existing is { HasEnded: false })
                {
                    created = ex is BillingOutcomeUnknownException;
                    if (existing.IsBeingCreated && attempt < MaxAttempts)
                    {
                        await Task.Delay(_conflictDelay * attempt, cancellationToken);
                        continue;
                    }
                    return new SubscribeResult(existing, created);
                }

                lastEndedId = existing?.Id ?? lastEndedId;
                await WaitForCompetingRequestAsync(ex, attempt, cancellationToken);
            }
        }
    }

    /// <summary>
    /// A reference can be taken while no record is visible yet, because a competing request is still in progress.
    /// It will either succeed, and its record can be found, or fail, and the reference becomes available again.
    /// </summary>
    private async Task WaitForCompetingRequestAsync(BillingException reason, int attempt, CancellationToken cancellationToken)
    {
        if (reason is BillingOutcomeUnknownException)
        {
            // The billing system is in trouble. The user can safely try again later.
            throw reason;
        }

        if (attempt == MaxAttempts)
        {
            _logger.LogWarning("Gave up after {Attempts} conflicting attempts to create a billing record", attempt);
            throw new BillingUnavailableException(reason);
        }

        await Task.Delay(_conflictDelay * attempt, cancellationToken);
    }

    private static void EnsureCanBeSold(SubscriptionPlan plan)
    {
        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }
    }

    // User names are case-insensitive, whereas the casing that ends up in a token is whatever the user typed.
    private static string CustomerReference(Subscriber subscriber)
        => $"eshoponweb:{Guard.Against.NullOrWhiteSpace(subscriber.UserName, nameof(subscriber.UserName)).ToLowerInvariant()}";

    private static string SubscriptionReference(long customerId, string planHandle, long? lastEndedId)
        => $"eshoponweb:{customerId}:{planHandle}" + (lastEndedId is null ? "" : $":after-{lastEndedId}");
}
