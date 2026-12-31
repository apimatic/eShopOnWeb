using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// The provider is the system of record for reads. Every create follows one order:
/// claim it locally, look it up at the provider, create it, record the result.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxAttempts = 5;
    private const int SweepBatchSize = 50;

    private readonly IBillingGateway _gateway;
    private readonly IBillingClaimStore _claims;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _clock;
    private readonly SubscriptionTimings _timings;

    public SubscriptionService(IBillingGateway gateway,
        IBillingClaimStore claims,
        IAppLogger<SubscriptionService> logger,
        TimeProvider clock,
        SubscriptionTimings timings)
    {
        _gateway = gateway;
        _claims = claims;
        _logger = logger;
        _clock = clock;
        _timings = timings;
    }

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        WithinBudgetAsync(_timings.ReadBudget, (token, _) => _gateway.ListPlansAsync(token), cancellationToken);

    public Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken) =>
        WithinBudgetAsync(_timings.ReadBudget, async (token, _) =>
        {
            var customer = await _gateway.FindCustomerAsync(BillingReferences.ForCustomer(userName), token);
            return customer is null
                ? Array.Empty<PlanSubscription>()
                : await _gateway.ListSubscriptionsAsync(customer.Id, token);
        }, cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingFailure.InvalidRequest, "A plan handle is required.");
        }

        var newCustomer = DescribeCustomer(userName);

        return WithinBudgetAsync(_timings.SubscribeBudget, async (requestToken, writeToken) =>
        {
            var plan = await GetOfferedPlanAsync(planHandle, requestToken);

            var customer = await EnsureCustomerAsync(newCustomer, requestToken, writeToken);
            if (customer is null)
            {
                return new SubscribeResult(SubscribeOutcome.Pending, null);
            }

            return await EnsureSubscriptionAsync(customer, plan, requestToken, writeToken);
        }, cancellationToken);
    }

    public async Task SettleOutstandingAsync(CancellationToken cancellationToken)
    {
        var unsettled = await _claims.ListUnsettledAsync(
            _clock.GetUtcNow() - BillingClaim.SettlementWindow, SweepBatchSize);

        foreach (var claim in unsettled)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var providerId = await WithinBudgetAsync(_timings.ReadBudget, async (token, _) =>
                    claim.Kind == BillingClaimKind.Customer
                        ? (await _gateway.FindCustomerAsync(claim.Reference, token))?.Id
                        : (await _gateway.FindSubscriptionAsync(claim.Reference, token))?.Id, cancellationToken);

                if (providerId is not null)
                {
                    await CompleteAsync(claim, providerId.Value);
                }
                else if (claim.IsPastSettlementWindow(_clock.GetUtcNow()))
                {
                    // The write never took effect: let the shopper try again.
                    await ReleaseAsync(claim);
                }
            }
            catch (BillingException ex)
            {
                _logger.LogWarning("Billing claim {Reference} could not be settled yet: {Failure}", claim.Reference, ex.Failure);
            }
        }
    }

    private async Task<SubscriptionPlan> GetOfferedPlanAsync(string planHandle, CancellationToken token)
    {
        var catalog = await _gateway.ListPlansAsync(token);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        throw catalog.IsTruncated
            ? new BillingException(BillingFailure.TemporarilyUnavailable, "The plan could not be confirmed right now. Please try again.")
            : new BillingException(BillingFailure.InvalidRequest, "The requested plan is not offered.");
    }

    /// <returns>Null when the outcome is not known yet.</returns>
    private async Task<BillingCustomer?> EnsureCustomerAsync(NewBillingCustomer newCustomer,
        CancellationToken requestToken, CancellationToken writeToken)
    {
        var reference = newCustomer.Reference;
        var existing = await _gateway.FindCustomerAsync(reference, requestToken);
        if (existing is not null)
        {
            return existing;
        }

        var (hold, claim) = await AcquireAsync(reference, BillingClaimKind.Customer, requestToken);
        if (hold == ClaimHold.Busy)
        {
            return null;
        }

        existing = await LookUpUnderClaimAsync(hold, claim, token => _gateway.FindCustomerAsync(reference, token), requestToken);
        if (existing is not null)
        {
            await CompleteAsync(claim, existing.Id);
            return existing;
        }

        // A recorded customer the provider no longer knows is created again, but only once the
        // record is old enough to rule out that the provider is merely slow to show a new one.
        if (hold != ClaimHold.Won
            && !(claim.IsPastSettlementWindow(_clock.GetUtcNow()) && await TakeOverAsync(claim)))
        {
            return null;
        }

        try
        {
            var created = await _gateway.CreateCustomerAsync(newCustomer, writeToken);
            await CompleteAsync(claim, created.Id);
            return created;
        }
        catch (BillingException ex)
        {
            var settled = await SettleFailedWriteAsync(ex, claim,
                token => _gateway.FindCustomerAsync(reference, token), customer => customer.Id);
            return settled;
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan,
        CancellationToken requestToken, CancellationToken writeToken)
    {
        var subscriptions = await _gateway.ListSubscriptionsAsync(customer.Id, requestToken);
        var running = subscriptions.FirstOrDefault(s => !s.IsEnded && IsForPlan(s, customer, plan));
        if (running is not null)
        {
            return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, running);
        }

        // Each attempt gets its own reference, so a shopper can come back after a subscription ended.
        var usedReferences = subscriptions.Select(s => s.Reference).ToHashSet();
        var attempt = 0;
        for (var i = 0; i < MaxAttempts; i++)
        {
            string reference;
            do
            {
                reference = BillingReferences.ForSubscription(customer.Reference, plan.Handle, ++attempt);
            } while (usedReferences.Contains(reference));

            var (hold, claim) = await AcquireAsync(reference, BillingClaimKind.Subscription, requestToken);
            if (hold == ClaimHold.Busy)
            {
                return new SubscribeResult(SubscribeOutcome.Pending, null);
            }

            var existing = await LookUpUnderClaimAsync(hold, claim,
                token => _gateway.FindSubscriptionAsync(reference, token), requestToken);
            if (existing is not null)
            {
                await CompleteAsync(claim, existing.Id);
                if (!existing.IsEnded && existing.CustomerId == customer.Id && IsForPlan(existing, customer, plan))
                {
                    return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, existing);
                }

                continue; // This reference is used up.
            }

            if (hold == ClaimHold.Won)
            {
                return await CreateSubscriptionAsync(customer, plan, claim, writeToken);
            }

            // Recorded as created but not visible: either too new to show up, or gone for good.
            if (hold == ClaimHold.Unsettled || !claim.IsPastSettlementWindow(_clock.GetUtcNow()))
            {
                return new SubscribeResult(SubscribeOutcome.Pending, null);
            }
        }

        _logger.LogWarning("No usable subscription reference for {CustomerReference} on plan {PlanHandle} after {Attempts} attempts",
            customer.Reference, plan.Handle, MaxAttempts);
        throw new BillingException(BillingFailure.TemporarilyUnavailable, "The subscription could not be started right now. Please try again.");
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan,
        BillingClaim claim, CancellationToken writeToken)
    {
        try
        {
            var created = await _gateway.CreateSubscriptionAsync(customer.Id, plan.Handle, claim.Reference, writeToken);
            await CompleteAsync(claim, created.Id);
            _logger.LogInformation("Subscription {SubscriptionId} created for {CustomerReference} on plan {PlanHandle}, state {State}",
                created.Id, customer.Reference, plan.Handle, created.State);
            return new SubscribeResult(SubscribeOutcome.Created, created);
        }
        catch (BillingException ex)
        {
            var settled = await SettleFailedWriteAsync(ex, claim,
                token => _gateway.FindSubscriptionAsync(claim.Reference, token), subscription => subscription.Id);
            return settled is null
                ? new SubscribeResult(SubscribeOutcome.Pending, null)
                : new SubscribeResult(SubscribeOutcome.Created, settled);
        }
    }

    /// <summary>
    /// Establishes what a failed create really did. Returns what the provider holds under the claim's
    /// reference; null when that is not known yet; rethrows when the provider definitely refused.
    /// </summary>
    private async Task<T?> SettleFailedWriteAsync<T>(BillingException failure, BillingClaim claim,
        Func<CancellationToken, Task<T?>> lookUp, Func<T, int> idOf) where T : class
    {
        T? found = null;
        if (failure.Failure is BillingFailure.OutcomeUnknown or BillingFailure.Rejected)
        {
            try
            {
                // Not bound to the request's budget, which is probably what just ran out.
                found = await WithinBudgetAsync(_timings.SettleBudget, (token, _) => lookUp(token), CancellationToken.None);
            }
            catch (BillingException ex)
            {
                _logger.LogWarning("Lookup of {Reference} after a failed create failed too: {Failure}", claim.Reference, ex.Failure);
            }
        }

        if (found is not null)
        {
            await CompleteAsync(claim, idOf(found));
            return found;
        }

        if (failure.Failure == BillingFailure.OutcomeUnknown)
        {
            _logger.LogWarning("Outcome of creating {Reference} is unknown; it will be settled later", claim.Reference);
            await RecordAsync(claim, () => _claims.TryUpdateAsync(claim, c => c.MarkUnknown()));
            return null;
        }

        await ReleaseAsync(claim);
        throw failure;
    }

    /// <summary>Takes the claim, or waits briefly for the request that holds it.</summary>
    private async Task<(ClaimHold Hold, BillingClaim Claim)> AcquireAsync(string reference, BillingClaimKind kind, CancellationToken token)
    {
        var candidate = new BillingClaim(reference, kind, _clock.GetUtcNow());
        var giveUpAt = _clock.GetUtcNow() + _timings.ConcurrentWait;

        while (true)
        {
            if (await _claims.TryAddAsync(candidate))
            {
                return (ClaimHold.Won, candidate);
            }

            var existing = await _claims.FindAsync(reference);
            if (existing is not null)
            {
                if (existing.Status == BillingClaimStatus.Completed)
                {
                    return (ClaimHold.Completed, existing);
                }

                // The provider refuses a second customer with the same reference, so an unsettled customer
                // may be retried at once. It promises no such thing for subscriptions: those have to wait
                // until the earlier write can no longer arrive.
                var isUnknown = existing.Status == BillingClaimStatus.Unknown;
                if (existing.IsPastSettlementWindow(_clock.GetUtcNow()) || (isUnknown && kind == BillingClaimKind.Customer))
                {
                    if (await TakeOverAsync(existing))
                    {
                        return (ClaimHold.Won, existing);
                    }
                }
                else if (isUnknown)
                {
                    return (ClaimHold.Unsettled, existing);
                }
            }

            if (_clock.GetUtcNow() >= giveUpAt)
            {
                return (ClaimHold.Busy, candidate);
            }

            await Task.Delay(_timings.ConcurrentPollInterval, token);
        }
    }

    private async Task<T?> LookUpUnderClaimAsync<T>(ClaimHold hold, BillingClaim claim,
        Func<CancellationToken, Task<T?>> lookUp, CancellationToken token) where T : class
    {
        try
        {
            return await lookUp(token);
        }
        catch when (hold == ClaimHold.Won)
        {
            // Nothing has been sent under this claim, so nothing needs settling.
            await ReleaseAsync(claim);
            throw;
        }
    }

    private Task<bool> TakeOverAsync(BillingClaim claim) =>
        _claims.TryUpdateAsync(claim, c => c.Renew(_clock.GetUtcNow()));

    private Task CompleteAsync(BillingClaim claim, int providerId) =>
        claim.Status == BillingClaimStatus.Completed && claim.ProviderId == providerId
            ? Task.CompletedTask
            : RecordAsync(claim, () => _claims.TryUpdateAsync(claim, c => c.Complete(providerId)));

    private Task ReleaseAsync(BillingClaim claim) =>
        RecordAsync(claim, () => _claims.TryRemoveAsync(claim));

    /// <summary>
    /// The provider call is already decided at this point, so a failure to record it must not change the
    /// answer to the shopper. The claim then stays pending and the sweep settles it.
    /// </summary>
    private async Task RecordAsync(BillingClaim claim, Func<Task<bool>> record)
    {
        try
        {
            if (!await record())
            {
                _logger.LogWarning("Billing claim {Reference} was changed by someone else", claim.Reference);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Billing claim {Reference} could not be recorded: {Error}", claim.Reference, ex.Message);
        }
    }

    /// <summary>
    /// Runs a use case under one total time budget. The first token also ends with the caller;
    /// the second does not, and is for writes that must not be abandoned half way.
    /// </summary>
    private static async Task<T> WithinBudgetAsync<T>(TimeSpan budget,
        Func<CancellationToken, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(budget);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await action(request.Token, deadline.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.TemporarilyUnavailable,
                "Billing is taking too long to answer. Please try again.", innerException: ex);
        }
    }

    private static bool IsForPlan(PlanSubscription subscription, BillingCustomer customer, SubscriptionPlan plan) =>
        subscription.PlanHandle is not null
            ? string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.Ordinal)
            : BillingReferences.IsForPlan(subscription.Reference, customer.Reference, plan.Handle);

    private static NewBillingCustomer DescribeCustomer(string userName)
    {
        // This shop's usernames are email addresses, and all it knows about a shopper.
        var email = userName.Trim();
        if (!MailAddress.TryCreate(email, out var address) || address.Address != email)
        {
            throw new BillingException(BillingFailure.InvalidRequest, "Subscribing requires an account with a valid email address.");
        }

        return new NewBillingCustomer(BillingReferences.ForCustomer(userName), address.User, "Shopper", email);
    }

    private enum ClaimHold
    {
        /// <summary>This request holds the claim and may write.</summary>
        Won,
        /// <summary>The write was made earlier.</summary>
        Completed,
        /// <summary>An earlier write may still turn up at the provider.</summary>
        Unsettled,
        /// <summary>Another request is still working on it.</summary>
        Busy
    }
}
