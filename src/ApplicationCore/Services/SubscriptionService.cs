using System;
using System.Collections.Generic;
using System.Globalization;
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
/// Orchestrates the subscribe flow against the billing system of record.
/// </summary>
/// <remarks>
/// <para>
/// No subscription state is stored in eShopOnWeb. The link between an eShopOnWeb user and their
/// billing customer is the customer <c>reference</c> held by the billing system, so the mapping
/// survives restarts, redeployments and a wiped local database.
/// </para>
/// <para>Idempotency is layered:</para>
/// <list type="number">
/// <item>Requests of one shopper are serialized inside this process (<see cref="KeyedAsyncLock"/>).</item>
/// <item>The billing system refuses a second customer with the same reference; we then adopt the winner.</item>
/// <item>Before enrolling we read the customer's subscriptions and return a live one for the plan.</item>
/// <item>
/// The create call carries a deterministic duplicate-request token, so two API instances racing
/// past step 3 cannot both create a subscription: the loser is told "duplicate" and reads the winner back.
/// </item>
/// </list>
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    /// <summary>Last name sent to the billing system when the shopper did not provide one.</summary>
    public const string FallbackLastName = "Shopper";

    /// <summary>
    /// Length of the window in which identical subscribe requests share one duplicate-request
    /// token. It has to outlast a slow create call (the billing system cuts requests off after two
    /// minutes) and should be short enough that a token burnt on another API instance stops
    /// getting in the way quickly.
    /// </summary>
    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan[] _defaultReconcileDelays =
    {
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2)
    };

    private readonly IBillingGateway _gateway;
    private readonly KeyedAsyncLock _locks;
    private readonly RejectedAttemptLedger _rejectedAttempts;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _timeProvider;

    public SubscriptionService(IBillingGateway gateway, KeyedAsyncLock locks, RejectedAttemptLedger rejectedAttempts,
        IAppLogger<SubscriptionService> logger, TimeProvider? timeProvider = null)
    {
        _gateway = gateway;
        _locks = locks;
        _rejectedAttempts = rejectedAttempts;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Pauses between attempts to read back a subscription that a concurrent, identical request is
    /// still creating. One read is attempted before the first pause.
    /// </summary>
    public IReadOnlyList<TimeSpan> ReconcileDelays { get; init; } = _defaultReconcileDelays;

    /// <summary>
    /// How long a subscribe request waits for an earlier request of the same shopper to finish
    /// before giving up with <see cref="SubscriptionInProgressException"/>.
    /// </summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        return _gateway.ListPlansAsync(cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        planHandle = planHandle.Trim();

        // Only plans of the configured catalog can be bought through the store, whatever else
        // exists on the billing site. Handles are case sensitive in the billing system.
        var plans = await _gateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(planHandle);
        }

        // One subscribe at a time per shopper. A request that cannot get its turn in time gives up
        // instead of queueing without bound behind a slow billing call.
        using var turn = await _locks.TryAcquireAsync(subscriber.Reference, LockTimeout, cancellationToken);
        if (turn is null)
        {
            throw new SubscriptionInProgressException(plan.Handle);
        }

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);

        var subscriptions = await _gateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var existing = FindLive(subscriptions, plan.Handle);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Billing customer {CustomerId} already holds subscription {SubscriptionId} ({State}) to plan {PlanHandle}; returning it.",
                customer.Id, existing.Id, existing.State, plan.Handle);
            return new SubscribeResult(existing, Created: false);
        }

        var attemptKey = BuildAttemptKey(customer.Id, plan.Handle, subscriptions.Count, _timeProvider.GetUtcNow());
        var idempotencyKey = BuildIdempotencyKey(attemptKey, _rejectedAttempts.GetRejectionCount(attemptKey));

        BillingSubscription created;
        try
        {
            created = await _gateway.CreateSubscriptionAsync(subscriber.Reference, plan.Handle, idempotencyKey, cancellationToken);
        }
        catch (BillingRejectedException)
        {
            // A definitive "no": nothing was created, but the billing system has consumed the
            // token. Rotate it so the shopper's next attempt is evaluated rather than
            // dismissed as a duplicate of this one.
            _rejectedAttempts.RecordRejection(attemptKey);
            throw;
        }
        catch (DuplicateBillingRequestException)
        {
            // The billing system already holds a request with this token: an identical request
            // (most likely from another API instance) won the race. Its outcome is not in this
            // response, so read it back rather than retrying blindly.
            _logger.LogWarning(
                "Billing system reported a duplicate subscribe request for billing customer {CustomerId} and plan {PlanHandle}; reconciling.",
                customer.Id, plan.Handle);

            var winner = await WaitForLiveSubscriptionAsync(customer.Id, plan.Handle, cancellationToken);
            if (winner is null)
            {
                throw new SubscriptionInProgressException(plan.Handle);
            }
            return new SubscribeResult(winner, Created: false);
        }
        catch (BillingUnavailableException)
        {
            // Timeout / dropped connection: the billing system may well have created the
            // subscription. Look before telling the caller it failed.
            var recovered = await TryFindLiveAsync(customer.Id, plan.Handle, cancellationToken);
            if (recovered is null)
            {
                throw;
            }

            _logger.LogWarning(
                "Create-subscription call for billing customer {CustomerId} failed in transit but subscription {SubscriptionId} exists; returning it.",
                customer.Id, recovered.Id);
            return new SubscribeResult(recovered, Created: true);
        }

        _logger.LogInformation(
            "Created subscription {SubscriptionId} ({State}) to plan {PlanHandle} for billing customer {CustomerId}.",
            created.Id, created.State, plan.Handle, customer.Id);

        return new SubscribeResult(await ReadBackAsync(created, cancellationToken), Created: true);
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string subscriberReference,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(subscriberReference, nameof(subscriberReference));

        // Reading never creates a billing customer: a shopper who has not subscribed has none.
        var customer = await _gateway.FindCustomerByReferenceAsync(subscriberReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _gateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.IsLive)
            .ThenByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    /// <summary>
    /// Describes what a create-subscription call means: this customer, this plan, how many
    /// subscriptions the customer had when we decided to create one, and the current
    /// <see cref="DuplicateWindow"/>.
    /// </summary>
    /// <remarks>
    /// Identical concurrent requests - whichever API instance they land on - produce the same key
    /// and therefore the same token. A later, legitimate re-subscription gets a new one: after a
    /// cancellation the subscription count has grown, and in any case the window rolls over.
    /// </remarks>
    public static string BuildAttemptKey(string customerId, string planHandle, int existingSubscriptionCount, DateTimeOffset now)
    {
        var window = now.ToUnixTimeSeconds() / (long)DuplicateWindow.TotalSeconds;
        return string.Create(CultureInfo.InvariantCulture,
            $"eshop-subscribe|{customerId}|{planHandle}|{existingSubscriptionCount}|{window}");
    }

    /// <summary>
    /// Builds the duplicate-request token for an attempt. <paramref name="rejectionCount"/> rotates
    /// the token once the billing system has definitively refused the previous one.
    /// </summary>
    public static string BuildIdempotencyKey(string attemptKey, int rejectionCount)
    {
        var material = string.Create(CultureInfo.InvariantCulture, $"{attemptKey}|{rejectionCount}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var existing = await _gateway.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var newCustomer = new NewBillingCustomer(
            subscriber.Reference,
            subscriber.Email,
            subscriber.FirstName ?? DeriveFirstName(subscriber.Email),
            subscriber.LastName ?? FallbackLastName);

        try
        {
            var created = await _gateway.CreateCustomerAsync(newCustomer, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId}.", created.Id);
            return created;
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException or DuplicateBillingRequestException)
        {
            // Either a concurrent request created the customer between our lookup and our create
            // (the billing system allows one customer per reference), or our create did land but
            // its response was lost. In both cases the customer now exists: adopt it.
            var winner = await _gateway.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
            if (winner is null)
            {
                throw;
            }

            _logger.LogInformation("Adopted billing customer {CustomerId}, created concurrently by another request.", winner.Id);
            return winner;
        }
    }

    private async Task<BillingSubscription> ReadBackAsync(BillingSubscription created, CancellationToken cancellationToken)
    {
        // Confirm what the billing system actually holds. The subscription exists at this point,
        // so a failed read-back must not turn a successful signup into an error.
        try
        {
            return await _gateway.GetSubscriptionAsync(created.Id, cancellationToken) ?? created;
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Could not read back subscription {SubscriptionId} after creating it: {Reason}", created.Id, ex.Message);
            return created;
        }
    }

    private async Task<BillingSubscription?> WaitForLiveSubscriptionAsync(string customerId, string planHandle,
        CancellationToken cancellationToken)
    {
        // Keep looking until the winner's subscription exists AND has left its transient creation
        // state, so the caller is told the real state and next billing date. If it is still being
        // created when we run out of patience, what we have is returned as is.
        var found = await TryFindLiveAsync(customerId, planHandle, cancellationToken);
        foreach (var delay in ReconcileDelays)
        {
            if (found is not null && !SubscriptionStates.IsBeingCreated(found.State))
            {
                break;
            }

            await Task.Delay(delay, cancellationToken);
            found = await TryFindLiveAsync(customerId, planHandle, cancellationToken);
        }

        return found;
    }

    private async Task<BillingSubscription?> TryFindLiveAsync(string customerId, string planHandle,
        CancellationToken cancellationToken)
    {
        try
        {
            return FindLive(await _gateway.ListSubscriptionsAsync(customerId, cancellationToken), planHandle);
        }
        catch (BillingUnavailableException)
        {
            return null;
        }
    }

    private static BillingSubscription? FindLive(IEnumerable<BillingSubscription> subscriptions, string planHandle)
    {
        return subscriptions
            .Where(s => s.IsLive && string.Equals(s.PlanHandle, planHandle, StringComparison.Ordinal))
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();
    }

    private static string DeriveFirstName(string email)
    {
        var at = email.IndexOf('@');
        var localPart = (at > 0 ? email[..at] : email).Trim();
        return localPart.Length == 0 ? "eShopOnWeb" : localPart;
    }
}
