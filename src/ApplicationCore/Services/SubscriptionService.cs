using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscribes shoppers to plans. The billing provider is the source of truth for every read; local claims exist only to
/// stop the same write from being sent twice and to settle writes whose outcome was lost.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    /// <summary>What the reads of one request may take in total. A write that has started is never cut short by it.</summary>
    private static readonly TimeSpan _requestBudget = TimeSpan.FromSeconds(25);

    /// <summary>What looking a write up again may take after it failed.</summary>
    private static readonly TimeSpan _settleBudget = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan _settleRetryDelay = TimeSpan.FromSeconds(1.5);
    private const int SETTLE_ATTEMPTS = 4;

    /// <summary>How long a second request waits for the one holding the claim, and how often it looks.</summary>
    private static readonly TimeSpan _claimWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _claimPollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Longer than any request can run, so a claim this old belongs to a request that is gone.</summary>
    private static readonly TimeSpan _claimExpiry = TimeSpan.FromMinutes(2);

    private const int MAX_REFERENCES_TRIED = 5;

    private readonly IBillingGateway _gateway;
    private readonly IBillingClaimStore _claims;
    private readonly TimeProvider _timeProvider;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway gateway,
        IBillingClaimStore claims,
        TimeProvider timeProvider,
        IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken)
        => WithinBudgetAsync(_gateway.GetPlansAsync, cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        return WithinBudgetAsync(token => SubscribeCoreAsync(subscriber, planHandle, token), cancellationToken);
    }

    public Task<SubscriberSubscriptions> GetSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        return WithinBudgetAsync(token => GetSubscriptionsCoreAsync(subscriber, token), cancellationToken);
    }

    private async Task<SubscribeResult> SubscribeCoreAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken)
    {
        var plan = await GetOfferedPlanAsync(planHandle, cancellationToken);
        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);

        var subscriptions = await _gateway.GetSubscriptionsAsync(customer.Id, cancellationToken);

        // Requests racing each other see the same subscriptions, derive the same reference and so contend for the same
        // claim. An ended subscription moves the number on, which is what allows subscribing again.
        var prefix = $"{subscriber.Reference}-{plan.Handle}-";
        var latest = subscriptions.Select(s => GetReferenceNumber(s.Reference, prefix)).DefaultIfEmpty(0).Max();
        var isLatestInFlight = latest > 0 && await IsInFlightAsync(GetSubscriptionKey(prefix, latest), cancellationToken);
        var number = isLatestInFlight ? latest : latest + 1;

        var live = subscriptions.FirstOrDefault(s => s.PlanHandle == plan.Handle && !s.HasEnded
            && !(isLatestInFlight && GetReferenceNumber(s.Reference, prefix) == latest));
        if (live != null)
        {
            _logger.LogInformation("Subscriber {Subscriber} already holds subscription {SubscriptionId} to plan {Plan}",
                subscriber.Reference, live.Id, plan.Handle);
            return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, plan, live);
        }

        for (var tried = 0; tried < MAX_REFERENCES_TRIED; tried++, number++)
        {
            var reference = prefix + number.ToString(CultureInfo.InvariantCulture);
            var write = await WriteOnceAsync(
                new BillingClaim(GetSubscriptionKey(prefix, number), subscriber.Reference, reference, plan.Handle, _timeProvider.GetUtcNow()),
                token => _gateway.FindSubscriptionAsync(reference, token),
                () => _gateway.CreateSubscriptionAsync(customer.Id, plan, reference),
                subscription => subscription.Id,
                cancellationToken);

            if (write.Value == null)
            {
                return new SubscribeResult(SubscribeOutcome.PendingConfirmation, plan, null);
            }

            if (write.WasCreated)
            {
                _logger.LogInformation("Subscriber {Subscriber} subscribed to plan {Plan}: subscription {SubscriptionId}",
                    subscriber.Reference, plan.Handle, write.Value.Id);
                return new SubscribeResult(SubscribeOutcome.Created, plan, write.Value);
            }

            if (!write.Value.HasEnded)
            {
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, plan, write.Value);
            }
        }

        throw new BillingException(BillingFailure.ProviderError, "The subscription could not be created. Please contact support.");
    }

    private async Task<SubscriptionPlan> GetOfferedPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var catalog = await _gateway.GetPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => p.Handle == planHandle);
        if (plan != null)
        {
            return plan;
        }

        if (catalog.IsTruncated)
        {
            throw new BillingException(BillingFailure.ProviderError,
                "The plan catalog could not be read in full, so the plan could not be checked.");
        }

        throw new SubscriptionPlanNotFoundException(planHandle);
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _gateway.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customer != null)
        {
            return customer;
        }

        var write = await WriteOnceAsync(
            new BillingClaim($"customer:{subscriber.Reference}", subscriber.Reference, subscriber.Reference, null, _timeProvider.GetUtcNow()),
            token => _gateway.FindCustomerAsync(subscriber.Reference, token),
            () => _gateway.CreateCustomerAsync(subscriber),
            created => created.Id,
            cancellationToken);

        // Without a customer no subscription was attempted, so this is not "pending": say that nothing was created.
        return write.Value ?? throw new BillingException(BillingFailure.Unavailable,
            "Your billing account is still being set up. No subscription was created; please try again shortly.");
    }

    /// <summary>
    /// Claims a write, sends it, and records the result. When it is unclear whether a write took effect, the provider is
    /// asked for the reference the write carried.
    /// </summary>
    private async Task<ProviderWrite<T>> WriteOnceAsync<T>(BillingClaim newClaim,
        Func<CancellationToken, Task<T?>> find,
        Func<Task<T>> create,
        Func<T, int> getId,
        CancellationToken cancellationToken) where T : class
    {
        var (claim, isMine, isRecovered) = await AcquireClaimAsync(newClaim, cancellationToken);
        if (!isMine && claim.State == BillingClaimState.InProgress)
        {
            // The request holding the claim is still waiting for the provider. A lookup now would prove nothing: Maxio
            // shows a subscription while it is being created, and removes it again when it then refuses it.
            return new ProviderWrite<T>(null, WasCreated: false);
        }

        T? existing;
        try
        {
            // Also needed when the claim is ours: the local store may have been reset, or the claim taken over from a
            // request that died after its write went out.
            existing = await find(cancellationToken);
        }
        catch when (isMine)
        {
            await RecordAsync(claim, isRecovered ? MarkUnknownAsync : ReleaseAsync);
            throw;
        }

        if (existing != null)
        {
            await CompleteAsync(claim, getId(existing));
            return new ProviderWrite<T>(existing, WasCreated: false);
        }

        if (!isMine)
        {
            return new ProviderWrite<T>(null, WasCreated: false);
        }

        T created;
        try
        {
            created = await create();
        }
        catch (BillingException ex)
        {
            var isOutcomeUnknown = ex.Failure == BillingFailure.OutcomeUnknown;
            var found = await SettleAsync(claim, find, isOutcomeUnknown);
            if (found != null)
            {
                await CompleteAsync(claim, getId(found));
                return new ProviderWrite<T>(found, WasCreated: isOutcomeUnknown);
            }

            if (isOutcomeUnknown)
            {
                _logger.LogWarning("The outcome of billing write {Claim} is unknown; it will be settled when it is next read", claim.Key);
                await RecordAsync(claim, MarkUnknownAsync);
                return new ProviderWrite<T>(null, WasCreated: false);
            }

            await RecordAsync(claim, ReleaseAsync);
            throw;
        }

        await CompleteAsync(claim, getId(created));
        return new ProviderWrite<T>(created, WasCreated: true);
    }

    private async Task<AcquiredClaim> AcquireClaimAsync(BillingClaim newClaim, CancellationToken cancellationToken)
    {
        var waitUntil = _timeProvider.GetUtcNow() + _claimWait;
        while (true)
        {
            if (await _claims.TryAddAsync(newClaim, cancellationToken))
            {
                return new AcquiredClaim(newClaim, IsMine: true, IsRecovered: false);
            }

            var held = await _claims.GetAsync(newClaim.Key, cancellationToken);
            if (held != null && IsExpired(held))
            {
                var recovered = await _claims.TryUpdateAsync(held, c => c.Restart(_timeProvider.GetUtcNow()), cancellationToken);
                if (recovered != null)
                {
                    _logger.LogWarning("Took over abandoned billing claim {Claim}", held.Key);
                    return new AcquiredClaim(recovered, IsMine: true, IsRecovered: true);
                }
            }
            else if (held != null && (held.State != BillingClaimState.InProgress || _timeProvider.GetUtcNow() >= waitUntil))
            {
                return new AcquiredClaim(held, IsMine: false, IsRecovered: false);
            }

            await Task.Delay(_claimPollInterval, cancellationToken);
        }
    }

    /// <summary>
    /// Looks a failed write up. After a refusal the provider is done, so one look is enough. After a lost answer it may
    /// still be working: look a few times, and only believe what is still there on the next look.
    /// </summary>
    private async Task<T?> SettleAsync<T>(BillingClaim claim, Func<CancellationToken, Task<T?>> find, bool isOutcomeUnknown) where T : class
    {
        // Its own deadline: the caller's may be spent, and the caller may have hung up.
        using var timeout = new CancellationTokenSource(_settleBudget);
        try
        {
            var found = await find(timeout.Token);
            if (!isOutcomeUnknown)
            {
                return found;
            }

            for (var attempt = 2; attempt <= SETTLE_ATTEMPTS; attempt++)
            {
                await Task.Delay(_settleRetryDelay, timeout.Token);
                var wasFound = found != null;
                found = await find(timeout.Token);
                if (wasFound && found != null)
                {
                    return found;
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogWarning("Could not look up billing write {Claim} after it failed: {Reason}", claim.Key, ex.Message);
            return null;
        }
    }

    private async Task<SubscriberSubscriptions> GetSubscriptionsCoreAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _gateway.FindCustomerAsync(subscriber.Reference, cancellationToken);
        var subscriptions = customer == null
            ? new List<PlanSubscription>()
            : new List<PlanSubscription>(await _gateway.GetSubscriptionsAsync(customer.Id, cancellationToken));
        var pending = new List<PendingSubscription>();

        foreach (var claim in await _claims.GetUnsettledAsync(subscriber.Reference, cancellationToken))
        {
            if (claim.PlanHandle == null)
            {
                await SettleCustomerClaimAsync(claim, customer);
                continue;
            }

            var subscription = subscriptions.FirstOrDefault(s => s.Reference == claim.ProviderReference);
            if (IsInFlight(claim))
            {
                // Another request is still creating it and will record the result.
                if (subscription == null)
                {
                    pending.Add(new PendingSubscription(claim.PlanHandle, claim.UpdatedAt));
                }

                continue;
            }

            if (subscription == null)
            {
                try
                {
                    subscription = await _gateway.FindSubscriptionAsync(claim.ProviderReference, cancellationToken);
                }
                catch (BillingException ex)
                {
                    _logger.LogWarning("Could not settle billing claim {Claim}: {Reason}", claim.Key, ex.Message);
                    pending.Add(new PendingSubscription(claim.PlanHandle, claim.UpdatedAt));
                    continue;
                }

                if (subscription == null)
                {
                    if (IsExpired(claim))
                    {
                        _logger.LogWarning("Billing claim {Claim} never took effect; released", claim.Key);
                        await RecordAsync(claim, ReleaseAsync);
                    }
                    else
                    {
                        pending.Add(new PendingSubscription(claim.PlanHandle, claim.UpdatedAt));
                    }

                    continue;
                }
            }

            await CompleteAsync(claim, subscription.Id);
            if (subscriptions.All(s => s.Id != subscription.Id))
            {
                subscriptions.Add(subscription);
            }
        }

        return new SubscriberSubscriptions(subscriptions.OrderByDescending(s => s.CreatedAt).ToList(), pending);
    }

    private async Task SettleCustomerClaimAsync(BillingClaim claim, BillingCustomer? customer)
    {
        if (customer != null)
        {
            await CompleteAsync(claim, customer.Id);
        }
        else if (IsExpired(claim))
        {
            await RecordAsync(claim, ReleaseAsync);
        }
    }

    private static string GetSubscriptionKey(string referencePrefix, int number)
        => string.Create(CultureInfo.InvariantCulture, $"subscription:{referencePrefix}{number}");

    private async Task<bool> IsInFlightAsync(string claimKey, CancellationToken cancellationToken)
        => await _claims.GetAsync(claimKey, cancellationToken) is { } claim && IsInFlight(claim);

    /// <summary>True while a running request holds the claim, so what the provider shows for it is not final.</summary>
    private bool IsInFlight(BillingClaim claim) => claim.State == BillingClaimState.InProgress && !IsExpired(claim);

    private bool IsExpired(BillingClaim claim) => _timeProvider.GetUtcNow() - claim.UpdatedAt >= _claimExpiry;

    private Task CompleteAsync(BillingClaim claim, int providerId)
        => claim.State == BillingClaimState.Completed
            ? Task.CompletedTask
            : RecordAsync(claim, c => _claims.TryUpdateAsync(c, x => x.Complete(providerId, _timeProvider.GetUtcNow()), CancellationToken.None));

    private Task MarkUnknownAsync(BillingClaim claim)
        => _claims.TryUpdateAsync(claim, c => c.MarkUnknown(_timeProvider.GetUtcNow()), CancellationToken.None);

    private Task ReleaseAsync(BillingClaim claim) => _claims.TryRemoveAsync(claim, CancellationToken.None);

    /// <summary>
    /// Records what is already decided at the provider. If the store fails here the claim expires and is settled from the
    /// provider, so the shopper still gets the real answer instead of an error.
    /// </summary>
    private async Task RecordAsync(BillingClaim claim, Func<BillingClaim, Task> record)
    {
        try
        {
            await record(claim);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not update billing claim {Claim}: {Reason}", claim.Key, ex.Message);
        }
    }

    private static int GetReferenceNumber(string? reference, string prefix)
        => reference != null
            && reference.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(reference.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : 0;

    private static async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(_requestBudget);
        try
        {
            return await work(budget.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable, "The billing provider took too long to answer. Please try again.", ex);
        }
    }

    private record AcquiredClaim(BillingClaim Claim, bool IsMine, bool IsRecovered);

    /// <param name="Value">What the provider holds; null when that could not be confirmed.</param>
    /// <param name="WasCreated">True when this request created it.</param>
    private record ProviderWrite<T>(T? Value, bool WasCreated) where T : class;
}
