using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscription signup rules. The billing system is the only store of record: a shopper is linked to
/// their billing customer by reference, so nothing has to be persisted on the eShop side.
///
/// Duplicates are prevented in three layers: an in-process lock per customer, a read of the customer's
/// subscriptions before creating one, and an idempotency key that the billing system enforces across
/// application instances.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    /// <summary>
    /// How long two instances of the app derive the same idempotency key. It matches the 120 seconds
    /// Maxio allows a request to run, and is short so that an attempt that failed elsewhere cannot
    /// block the shopper for long.
    /// </summary>
    private static readonly TimeSpan IdempotencyWindow = TimeSpan.FromMinutes(2);

    private const int DuplicateReadBackAttempts = 4;

    private readonly IBillingGateway _billing;
    private readonly ISubscriberProfileProvider _profiles;
    private readonly SubscriptionRequestCoordinator _coordinator;
    private readonly TimeProvider _timeProvider;

    public SubscriptionService(IBillingGateway billing,
        ISubscriberProfileProvider profiles,
        SubscriptionRequestCoordinator coordinator,
        TimeProvider timeProvider)
    {
        _billing = billing;
        _profiles = profiles;
        _coordinator = coordinator;
        _timeProvider = timeProvider;
    }

    /// <summary>Delay between reads while waiting for a competing request to finish.</summary>
    public TimeSpan DuplicateReadBackDelay { get; init; } = TimeSpan.FromSeconds(1);

    public static string CustomerReferenceFor(string userName) => userName.Trim().ToLowerInvariant();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var customer = await _billing.FindCustomerAsync(CustomerReferenceFor(userName), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var profile = await _profiles.FindAsync(userName, cancellationToken) ?? throw new UnknownSubscriberException();

        // Only plans in the configured catalog can be bought, whatever else exists on the billing site.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle.Trim());

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException(new[]
            {
                $"Plan '{plan.Handle}' requires a payment method, which this API does not collect."
            });
        }

        var reference = CustomerReferenceFor(userName);
        using var signupLock = await _coordinator.LockAsync(reference, cancellationToken);

        var customer = await EnsureCustomerAsync(reference, profile, cancellationToken);

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var ongoing = FindOngoing(subscriptions, plan.Handle);
        if (ongoing is not null)
        {
            return new SubscribeResult(ongoing, AlreadySubscribed: true);
        }

        var idempotencyKey = CreateIdempotencyKey(customer.Id, plan.Handle, subscriptions);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // Writes ignore the caller's cancellation: abandoning a signup midway because the
            // browser disconnected would leave its outcome unknown.
            var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, idempotencyKey, CancellationToken.None);
            return new SubscribeResult(created, AlreadySubscribed: false);
        }
        catch (BillingDuplicateRequestException)
        {
            // Another instance got there first; it may still be in flight.
            var winner = await ReadBackAsync(customer.Id, plan.Handle, DuplicateReadBackAttempts);
            return winner is not null
                ? new SubscribeResult(winner, AlreadySubscribed: true)
                : throw new SubscriptionInProgressException();
        }
        catch (BillingUnavailableException ex) when (ex.OutcomeUnknown)
        {
            var created = await TryReadBackAsync(customer.Id, plan.Handle);
            if (created is null)
            {
                throw;
            }

            return new SubscribeResult(created, AlreadySubscribed: false);
        }
        catch (BillingRejectedException)
        {
            _coordinator.RecordRejection(customer.Id, plan.Handle);
            throw;
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(string reference, SubscriberProfile profile,
        CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return await _billing.CreateCustomerAsync(reference, profile, CancellationToken.None);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException { OutcomeUnknown: true })
        {
            // The billing system keeps references unique, so losing a race shows up as a rejection.
            var winner = await _billing.FindCustomerAsync(reference, CancellationToken.None);
            if (winner is null)
            {
                throw;
            }

            return winner;
        }
    }

    private static CustomerSubscription? FindOngoing(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s => s.IsOngoing && string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));

    private async Task<CustomerSubscription?> ReadBackAsync(long customerId, string planHandle, int attempts)
    {
        for (var attempt = 1; ; attempt++)
        {
            var found = FindOngoing(await _billing.ListSubscriptionsAsync(customerId, CancellationToken.None), planHandle);
            if (found is not null || attempt >= attempts)
            {
                return found;
            }

            await Task.Delay(DuplicateReadBackDelay);
        }
    }

    private async Task<CustomerSubscription?> TryReadBackAsync(long customerId, string planHandle)
    {
        try
        {
            return await ReadBackAsync(customerId, planHandle, attempts: 1);
        }
        catch (BillingException)
        {
            // The original failure is the one worth reporting.
            return null;
        }
    }

    private string CreateIdempotencyKey(long customerId, string planHandle, IEnumerable<CustomerSubscription> subscriptions)
    {
        // Ended subscriptions are counted so that signing up again after a cancellation is a new request.
        var ended = subscriptions.Count(s => !s.IsOngoing && string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));
        var window = _timeProvider.GetUtcNow().Ticks / IdempotencyWindow.Ticks;
        var seed = $"{customerId}|{planHandle}|{ended}|{_coordinator.RejectionCount(customerId, planHandle)}|{window}";

        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(seed)).AsSpan(0, 16)).ToString();
    }
}
