using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Recurring-subscription use cases. The billing provider is the system of record: plans, prices,
/// subscription state and billing dates are always read from it. What this application keeps locally is
/// the <see cref="BillingClaim"/> - its guard against creating anything twice.
///
/// Every write follows the same order: claim (local, refused if already claimed) -> look the record up at
/// the provider -> create it only if it is not there -> record the result on the claim.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxClaimAttempts = 3;

    private readonly ISubscriptionBillingGateway _gateway;
    private readonly IBillingClaimStore _claims;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _clock;
    private readonly SubscriptionServiceOptions _options;

    public SubscriptionService(ISubscriptionBillingGateway gateway,
        IBillingClaimStore claims,
        IAppLogger<SubscriptionService> logger,
        TimeProvider clock,
        SubscriptionServiceOptions options)
    {
        _gateway = gateway;
        _claims = claims;
        _logger = logger;
        _clock = clock;
        _options = options;
    }

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken) =>
        WithinBudgetAsync(budget => _gateway.ListPlansAsync(budget), cancellationToken);

    public Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string buyerId, CancellationToken cancellationToken) =>
        WithinBudgetAsync<IReadOnlyList<BillingSubscription>>(async budget =>
        {
            // Read-only: a shopper who never subscribed has no billing customer, and looking must not create one.
            var customer = await _gateway.FindCustomerByReferenceAsync(BillingReferences.ForCustomer(buyerId), budget);
            if (customer is null)
            {
                return Array.Empty<BillingSubscription>();
            }

            return await _gateway.ListCustomerSubscriptionsAsync(customer.Id, budget);
        }, cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(BillingBuyer buyer, string productHandle, CancellationToken cancellationToken) =>
        WithinBudgetAsync(budget => SubscribeCoreAsync(buyer, productHandle, budget, cancellationToken), cancellationToken);

    private async Task<SubscribeResult> SubscribeCoreAsync(BillingBuyer buyer, string productHandle,
        CancellationToken budget, CancellationToken callerToken)
    {
        // The plan must be one this shop offers. Checked before any claim or write.
        var plan = await RequireOfferedPlanAsync(productHandle, budget);

        var customerReference = BillingReferences.ForCustomer(buyer.BuyerId);
        var customer = await EnsureAsync(
            newClaim: () => BillingClaim.ForCustomer(buyer.BuyerId, customerReference, _clock.GetUtcNow()),
            find: token => _gateway.FindCustomerByReferenceAsync(customerReference, token),
            create: token => _gateway.CreateCustomerAsync(
                new NewBillingCustomer(customerReference, buyer.FirstName, buyer.LastName, buyer.Email), token),
            idOf: found => found.Id,
            budget, callerToken);
        if (customer.Value is null)
        {
            return SubscribeResult.Pending;
        }

        var customerId = customer.Value.Id;
        var subscriptionReference = BillingReferences.ForSubscription(customerReference, plan.Handle);
        var subscription = await EnsureAsync(
            newClaim: () => BillingClaim.ForSubscription(buyer.BuyerId, subscriptionReference, plan.Handle, _clock.GetUtcNow()),
            find: token => _gateway.FindSubscriptionByReferenceAsync(subscriptionReference, customerId, token),
            create: token => _gateway.CreateSubscriptionAsync(
                new NewBillingSubscription(customerId, plan.Handle, subscriptionReference), token),
            idOf: found => found.Id,
            budget, callerToken);
        if (subscription.Value is null)
        {
            return SubscribeResult.Pending;
        }

        if (subscription.Created)
        {
            _logger.LogInformation("Created billing subscription {SubscriptionId} to plan {PlanHandle} for billing customer {CustomerId}.",
                subscription.Value.Id, plan.Handle, customerId);
        }
        else
        {
            _logger.LogInformation("Returned existing billing subscription {SubscriptionId} to plan {PlanHandle} for billing customer {CustomerId}.",
                subscription.Value.Id, plan.Handle, customerId);
        }

        return new SubscribeResult(
            subscription.Created ? SubscribeOutcome.Created : SubscribeOutcome.AlreadySubscribed,
            subscription.Value);
    }

    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string productHandle, CancellationToken budget)
    {
        var offered = await _gateway.ListPlansAsync(budget);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, productHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (offered.IsTruncated)
            {
                // The list was cut short, so "not in it" proves nothing about this plan.
                throw new BillingProviderException(BillingFailureKind.Unavailable,
                    "The plan catalog could not be read completely, so the plan could not be validated. Try again later.");
            }

            throw new SubscriptionPlanNotFoundException(productHandle);
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new SubscriptionPlanNotSupportedException(plan.Handle);
        }

        return plan;
    }

    /// <summary>
    /// Makes sure one record exists at the billing provider and returns it, creating it at most once
    /// however many requests ask at the same time. A null <see cref="Ensured{T}.Value"/> means the
    /// outcome is not known yet (another request is working on it, or an earlier write is unconfirmed).
    /// </summary>
    private async Task<Ensured<T>> EnsureAsync<T>(
        Func<BillingClaim> newClaim,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> create,
        Func<T, long> idOf,
        CancellationToken budget,
        CancellationToken callerToken) where T : class
    {
        for (var attempt = 0; attempt < MaxClaimAttempts; attempt++)
        {
            var claim = newClaim();

            // The insert is the guard: the store refuses a second claim for the same key. The read in
            // front of it is only a shortcut that spares a doomed insert when the claim plainly exists
            // (every repeat request); it decides nothing when it finds no row.
            var alreadyClaimed = await _claims.FindAsync(claim.Id, budget) is not null;
            if (!alreadyClaimed && await _claims.TryAddAsync(claim, budget))
            {
                return await RunAsClaimHolderAsync(claim, find, create, idOf, budget, callerToken);
            }

            // Someone else holds (or held) this claim. From here on this request never writes to the
            // provider for it; it only reads.
            _logger.LogWarning("Billing claim {ClaimId} is already held; answering from the existing record.", claim.Id);

            var existing = await WaitWhilePendingAsync(claim.Id, budget);
            if (existing is null)
            {
                continue; // released in the meantime (the provider refused the holder): claim again
            }

            var found = await find(budget);
            if (found is not null)
            {
                if (existing.Status != BillingClaimStatus.Completed)
                {
                    await CompleteAsync(existing, idOf(found));
                }

                return new Ensured<T>(found, Created: false);
            }

            if (!existing.IsStale(_clock.GetUtcNow(), _options.ClaimStaleAfter))
            {
                return Ensured<T>.Pending;
            }

            // Nobody has touched the claim for longer than any request can run, and the provider holds
            // nothing for its reference: the claim is void. Remove it (refused if it changed meanwhile)
            // and go round again to claim afresh.
            _logger.LogWarning("Billing claim {ClaimId} is stale ({Status}) and the provider has no matching record; removing it.",
                existing.Id, existing.Status);
            await _claims.TryDeleteAsync(existing, CancellationToken.None);
        }

        return Ensured<T>.Pending;
    }

    private async Task<Ensured<T>> RunAsClaimHolderAsync<T>(
        BillingClaim claim,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> create,
        Func<T, long> idOf,
        CancellationToken budget,
        CancellationToken callerToken) where T : class
    {
        T? found;
        try
        {
            // The provider may already hold the record (created before a restart, or by an attempt whose
            // answer was lost). Only a definite "not there" allows a create.
            found = await find(budget);
        }
        catch
        {
            await ReleaseAsync(claim); // nothing was written
            throw;
        }

        if (found is not null)
        {
            await CompleteAsync(claim, idOf(found));
            return new Ensured<T>(found, Created: false);
        }

        T created;
        try
        {
            created = await create(budget);
        }
        catch (BillingProviderException refusal) when (refusal.ProviderDidNotAct)
        {
            // A definite refusal. One refusal is not a failure, though: "this reference already exists".
            // So look once more before giving up.
            var existing = refusal.Kind == BillingFailureKind.Rejected ? await TryFindAsync(find, budget) : null;
            if (existing is not null)
            {
                await CompleteAsync(claim, idOf(existing));
                return new Ensured<T>(existing, Created: false);
            }

            await ReleaseAsync(claim);
            throw;
        }
        catch (Exception unknownOutcome)
        {
            // No answer, a timeout, a server error, an unreadable success, or our own cancellation while
            // the write was in flight: the provider may have acted. Settle it now instead of reporting a failure.
            var settled = await SettleUnknownOutcomeAsync(claim, find, idOf, unknownOutcome);
            if (settled is not null)
            {
                return new Ensured<T>(settled, Created: true);
            }

            if (unknownOutcome is BillingProviderException ||
                (unknownOutcome is OperationCanceledException && !callerToken.IsCancellationRequested))
            {
                return Ensured<T>.Pending;
            }

            throw;
        }

        await CompleteAsync(claim, idOf(created));
        return new Ensured<T>(created, Created: true);
    }

    /// <summary>
    /// Re-reads the provider after a write whose outcome is unknown, on its own time allowance (the
    /// request's budget may be what just expired). Found: the write landed and the claim is completed.
    /// Not found, or the re-read failed too: the claim is marked <see cref="BillingClaimStatus.Unknown"/>
    /// and the next request for the same key settles it (see <see cref="EnsureAsync{T}"/>).
    /// </summary>
    private async Task<T?> SettleUnknownOutcomeAsync<T>(
        BillingClaim claim,
        Func<CancellationToken, Task<T?>> find,
        Func<T, long> idOf,
        Exception cause) where T : class
    {
        T? found = null;
        var rereadSucceeded = true;
        using (var allowance = new CancellationTokenSource(_options.ReconcileTimeout))
        {
            try
            {
                found = await find(allowance.Token);
            }
            catch (Exception ex) when (ex is BillingProviderException or OperationCanceledException)
            {
                rereadSucceeded = false;
            }
        }

        if (found is not null)
        {
            _logger.LogWarning("The outcome of the write for billing claim {ClaimId} was unknown; a re-read found the record, so it is confirmed.", claim.Id);
            await CompleteAsync(claim, idOf(found));
            return found;
        }

        claim.MarkUnknown(_clock.GetUtcNow());
        await _claims.TryUpdateAsync(claim, CancellationToken.None);
        _logger.LogError(cause,
            "The outcome of the write for billing claim {ClaimId} is unknown (re-read succeeded: {RereadSucceeded}, record found: false). The claim is kept and will be settled by the next request.",
            claim.Id, rereadSucceeded);
        return null;
    }

    private async Task<BillingClaim?> WaitWhilePendingAsync(string claimId, CancellationToken budget)
    {
        var giveUpAt = _clock.GetUtcNow() + _options.DuplicateWait;
        while (true)
        {
            var existing = await _claims.FindAsync(claimId, budget);
            var now = _clock.GetUtcNow();
            if (existing is null ||
                existing.Status != BillingClaimStatus.Pending ||
                existing.IsStale(now, _options.ClaimStaleAfter) ||
                now >= giveUpAt)
            {
                return existing;
            }

            await Task.Delay(_options.DuplicatePollInterval, _clock, budget);
        }
    }

    private static async Task<T?> TryFindAsync<T>(Func<CancellationToken, Task<T?>> find, CancellationToken token) where T : class
    {
        try
        {
            return await find(token);
        }
        catch (Exception ex) when (ex is BillingProviderException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task CompleteAsync(BillingClaim claim, long providerId)
    {
        // Never cancelled: the provider already holds the record, so the result must be recorded.
        claim.Complete(providerId, _clock.GetUtcNow());
        if (!await _claims.TryUpdateAsync(claim, CancellationToken.None))
        {
            _logger.LogWarning("Billing claim {ClaimId} changed while its result was being recorded; leaving the newer state in place.", claim.Id);
        }
    }

    private async Task ReleaseAsync(BillingClaim claim)
    {
        if (!await _claims.TryDeleteAsync(claim, CancellationToken.None))
        {
            _logger.LogWarning("Billing claim {ClaimId} could not be released because it changed; it will expire instead.", claim.Id);
        }
    }

    /// <summary>
    /// The one place the total time bound lives: every provider call an inbound request makes runs on a
    /// single token that ends with the caller's own cancellation or the request budget, whichever is first.
    /// </summary>
    private async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken callerToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(_options.RequestBudget);
        try
        {
            return await work(budget.Token);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            // Our budget ran out - not the caller hanging up. That is a provider timeout, not a cancellation.
            throw new BillingProviderException(BillingFailureKind.Timeout,
                "The billing provider did not answer in time. Try again shortly.");
        }
    }

    private sealed record Ensured<T>(T? Value, bool Created) where T : class
    {
        public static Ensured<T> Pending { get; } = new(null, false);
    }
}
