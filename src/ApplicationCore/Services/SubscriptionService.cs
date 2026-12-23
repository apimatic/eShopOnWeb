using System;
using System.Collections.Generic;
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
/// Recurring-subscription use cases. The billing provider is the system of record: plans and subscriptions
/// are always read from it, and the store keeps only <see cref="BillingClaim"/> rows — the guard that makes
/// "subscribe" idempotent under double-clicks, client retries and multiple instances.
///
/// Every write to the provider follows one order: claim (insert, refused by the primary key for a second
/// caller) → provider call → record the result. A write whose outcome is unknown is settled by re-reading
/// the provider on the reference that was sent, never reported as a failure.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxClaimAttempts = 4;

    // The store's identity user has no name fields and the provider requires both; the first name is the
    // local part of the e-mail address and the last name is this neutral placeholder.
    private const string PlaceholderLastName = "Shopper";

    private readonly ISubscriptionBillingGateway _gateway;
    private readonly IBillingClaimStore _claims;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly SubscriptionServiceSettings _settings;
    private readonly TimeProvider _time;

    public SubscriptionService(
        ISubscriptionBillingGateway gateway,
        IBillingClaimStore claims,
        IAppLogger<SubscriptionService> logger,
        SubscriptionServiceSettings settings,
        TimeProvider time)
    {
        _gateway = gateway;
        _claims = claims;
        _logger = logger;
        _settings = settings;
        _time = time;
    }

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        WithinBudgetAsync(ct => _gateway.ListPlansAsync(ct), cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        return WithinBudgetAsync(ct => SubscribeCoreAsync(subscriber, planHandle, cancellationToken, ct), cancellationToken);
    }

    public Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        return WithinBudgetAsync(ct => ListSubscriptionsCoreAsync(subscriber, ct), cancellationToken);
    }

    private async Task<SubscribeResult> SubscribeCoreAsync(
        Subscriber subscriber, string planHandle, CancellationToken callerToken, CancellationToken ct)
    {
        // The plan a caller names must be one this store offers: validate it against the same listing that
        // backs the plans endpoint BEFORE any claim is taken or anything is written.
        var catalog = await _gateway.ListPlansAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (catalog.Truncated)
            {
                // "Not in a partial list" is not "not offered".
                throw new BillingProviderException(
                    BillingFailureKind.Unavailable,
                    "The plan catalog could not be read completely, so the plan could not be verified. Please try again.");
            }

            throw new UnknownSubscriptionPlanException(planHandle);
        }

        var customerReference = BillingReferences.ForCustomer(subscriber.BuyerId);
        var customer = await ExecuteClaimedWriteAsync(
            customerReference,
            now => BillingClaim.ForCustomer(customerReference, subscriber.BuyerId, now),
            trustCompletedClaim: true,
            find: token => _gateway.FindCustomerByReferenceAsync(customerReference, token),
            create: token => _gateway.CreateCustomerAsync(NewCustomer(subscriber, customerReference), token),
            idOf: c => c.Id,
            callerToken,
            ct);

        if (customer.Outcome == SubscribeOutcome.Pending)
        {
            _logger.LogWarning(
                "Subscribe pending: billing customer {CustomerReference} is not confirmed yet (plan {PlanHandle}).",
                customerReference, plan.Handle);
            return new SubscribeResult(SubscribeOutcome.Pending, plan.Handle, null);
        }

        var subscriptionReference = BillingReferences.ForSubscription(customerReference, plan.Handle);
        ClaimedWrite<BillingSubscription> subscription;
        try
        {
            subscription = await ExecuteClaimedWriteAsync(
                subscriptionReference,
                now => BillingClaim.ForSubscription(subscriptionReference, subscriber.BuyerId, plan.Handle, now),
                trustCompletedClaim: false,
                find: token => _gateway.FindSubscriptionByReferenceAsync(subscriptionReference, token),
                create: token => _gateway.CreateSubscriptionAsync(
                    new NewBillingSubscription(
                        subscriptionReference,
                        customerReference,
                        plan.Handle,
                        // No payment method is captured by the store. A plan that does not require one is
                        // billed by invoice; a plan that does is left on automatic collection, which the
                        // provider accepts only if the customer already has a payment method on file.
                        CollectByInvoice: !plan.RequiresPaymentMethod),
                    token),
                idOf: s => s.Id,
                callerToken,
                ct);
        }
        catch (BillingProviderException ex) when (ex.Kind == BillingFailureKind.Rejected)
        {
            await ForgetCustomerIfGoneAsync(customerReference);
            throw;
        }

        if (subscription.Outcome == SubscribeOutcome.Pending)
        {
            _logger.LogWarning(
                "Subscribe pending: subscription {SubscriptionReference} for customer {CustomerReference} on plan {PlanHandle} is not confirmed yet.",
                subscriptionReference, customerReference, plan.Handle);
        }
        else
        {
            _logger.LogInformation(
                "Subscribe settled: outcome {Outcome}, customer {CustomerReference} (provider id {CustomerId}), plan {PlanHandle}, subscription {SubscriptionReference} (provider id {SubscriptionId}), state {State}.",
                subscription.Outcome, customerReference, customer.ProviderId!, plan.Handle, subscriptionReference,
                subscription.ProviderId!, subscription.Value?.State ?? "unknown");
        }

        return new SubscribeResult(subscription.Outcome, plan.Handle, subscription.Value);
    }

    private async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsCoreAsync(Subscriber subscriber, CancellationToken ct)
    {
        var customerReference = BillingReferences.ForCustomer(subscriber.BuyerId);

        var claim = await _claims.FindAsync(customerReference, ct);
        if (claim is { State: BillingClaimState.Completed, ProviderId: int knownCustomerId })
        {
            var known = await _gateway.ListCustomerSubscriptionsAsync(knownCustomerId, ct);
            if (known is not null)
            {
                return known;
            }

            // The provider no longer knows the id recorded locally (ids are not stable across a site
            // re-seed, references are): forget it and resolve the customer by reference below.
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            claim = null;
        }

        var customer = await _gateway.FindCustomerByReferenceAsync(customerReference, ct);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        if (claim is null)
        {
            // Remember the customer id (e.g. after a restart emptied an in-memory store). A refusal just
            // means a concurrent request recorded it first.
            var adopted = BillingClaim.ForCustomer(customerReference, subscriber.BuyerId, _time.GetUtcNow());
            adopted.Complete(customer.Id, _time.GetUtcNow());
            await _claims.TryClaimAsync(adopted, CancellationToken.None);
        }

        return await _gateway.ListCustomerSubscriptionsAsync(customer.Id, ct) ?? Array.Empty<BillingSubscription>();
    }

    /// <summary>
    /// Makes one write to the provider exactly-once per <paramref name="reference"/>:
    /// claim → (adopt what the provider already holds, else create) → record.
    /// </summary>
    private async Task<ClaimedWrite<T>> ExecuteClaimedWriteAsync<T>(
        string reference,
        Func<DateTimeOffset, BillingClaim> newClaim,
        bool trustCompletedClaim,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> create,
        Func<T, int> idOf,
        CancellationToken callerToken,
        CancellationToken ct)
        where T : class
    {
        for (var attempt = 0; attempt < MaxClaimAttempts; attempt++)
        {
            // This read is only a fast path for the common replay ("already subscribed"): it spares the
            // store a refused insert. It is NOT the duplicate guard — two callers can both see "no claim".
            var existing = await _claims.FindAsync(reference, ct);
            if (existing is null)
            {
                // 1. Claim. The store's primary key refuses a second claim for the same reference, so only
                //    one caller ever gets past this line for a given write.
                var claim = newClaim(_time.GetUtcNow());
                if (await _claims.TryClaimAsync(claim, ct))
                {
                    return await WriteAsClaimHolderAsync(claim, find, create, idOf, callerToken, ct);
                }

                // Refused: someone else claimed it first. Follow the stored row's state.
                existing = await _claims.FindAsync(reference, ct);
                if (existing is null)
                {
                    continue; // released in the meantime — compete for it again
                }
            }

            if (existing is { State: BillingClaimState.Completed, ProviderId: int knownId })
            {
                if (trustCompletedClaim)
                {
                    return new ClaimedWrite<T>(SubscribeOutcome.AlreadySubscribed, null, knownId);
                }

                var current = await find(ct);
                if (current is not null)
                {
                    return new ClaimedWrite<T>(SubscribeOutcome.AlreadySubscribed, current, idOf(current));
                }

                // The provider is the system of record and no longer holds what the claim recorded
                // (e.g. the site was reset): drop the stale claim and start over.
                await _claims.ReleaseAsync(existing, CancellationToken.None);
                continue;
            }

            // Pending or Unknown: the write was (or is being) sent by another request.
            var abandoned = existing.IsAbandoned(_time.GetUtcNow(), _settings.ClaimAbandonedAfter);
            if (existing.State == BillingClaimState.Pending && !abandoned
                && await WaitForClaimToChangeAsync(existing, ct))
            {
                // The holder is still working (the double-click case) and has now finished, or released the
                // claim: re-evaluate, so this caller answers with the settled record rather than a
                // half-created one read from the provider mid-flight.
                continue;
            }

            // Settle from the provider on the reference the holder sent.
            var found = await find(ct);
            if (found is not null)
            {
                await RecordCompletedAsync(existing, idOf(found));
                return new ClaimedWrite<T>(SubscribeOutcome.AlreadySubscribed, found, idOf(found));
            }

            if (abandoned)
            {
                // Its holder is gone and the provider has nothing: take the claim over. The claim token
                // guards the update, so of several callers seeing the same stale row only one wins.
                if (await _claims.TryUpdateAsync(existing, c => c.TakeOver(_time.GetUtcNow()), ct))
                {
                    _logger.LogWarning("Took over abandoned billing claim {Reference} ({Kind}).", existing.Reference, existing.Kind);
                    return await WriteAsClaimHolderAsync(existing, find, create, idOf, callerToken, ct);
                }

                continue;
            }

            // Not confirmed by the provider and not ours to resend: report it as pending, never as failed.
            break;
        }

        return new ClaimedWrite<T>(SubscribeOutcome.Pending, null, null);
    }

    private async Task<ClaimedWrite<T>> WriteAsClaimHolderAsync<T>(
        BillingClaim claim,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> create,
        Func<T, int> idOf,
        CancellationToken callerToken,
        CancellationToken ct)
        where T : class
    {
        // 2a. Adopt. The claim store may be younger than the provider's data (an in-memory store after a
        //     restart, a restored database), so look before creating.
        T? alreadyThere;
        try
        {
            alreadyThere = await find(ct);
        }
        catch
        {
            // Nothing was sent to the provider: free the claim so the next attempt is not refused.
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw;
        }

        if (alreadyThere is not null)
        {
            await RecordCompletedAsync(claim, idOf(alreadyThere));
            return new ClaimedWrite<T>(SubscribeOutcome.AlreadySubscribed, alreadyThere, idOf(alreadyThere));
        }

        // 2b. Create — the one provider write this claim allows.
        T created;
        try
        {
            created = await create(ct);
        }
        catch (BillingProviderException ex) when (ex.OutcomeUnknown)
        {
            // Connection lost, timeout, server error or unreadable reply: the write may have landed.
            return await SettleUnknownOutcomeAsync(claim, find, idOf);
        }
        catch (OperationCanceledException)
        {
            // The request budget expired or the caller went away while the write was in flight: same thing.
            var settled = await SettleUnknownOutcomeAsync(claim, find, idOf);
            callerToken.ThrowIfCancellationRequested();
            return settled;
        }
        catch (BillingProviderException ex) when (ex.Kind == BillingFailureKind.Rejected)
        {
            // A refusal can also mean "this reference already exists"; the message is free text, so re-read
            // instead of parsing it.
            var raced = await TryFindAsync(find);
            if (raced is not null)
            {
                await RecordCompletedAsync(claim, idOf(raced));
                return new ClaimedWrite<T>(SubscribeOutcome.AlreadySubscribed, raced, idOf(raced));
            }

            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw;
        }
        catch (BillingProviderException)
        {
            // The provider answered and did not act (credentials, quota): free the claim.
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw;
        }

        // 3. Record the result.
        await RecordCompletedAsync(claim, idOf(created));
        return new ClaimedWrite<T>(SubscribeOutcome.Created, created, idOf(created));
    }

    /// <summary>
    /// Settles a write whose outcome is unknown by re-reading the provider on the reference that was sent.
    /// Found → the write landed: record it and return it. Not found, or the re-read failed too → the claim is
    /// kept in state Unknown (not released, not reported as failed) and the next request for the same
    /// reference settles it before doing anything else.
    /// </summary>
    private async Task<ClaimedWrite<T>> SettleUnknownOutcomeAsync<T>(
        BillingClaim claim, Func<CancellationToken, Task<T?>> find, Func<T, int> idOf)
        where T : class
    {
        var found = await TryFindAsync(find);
        if (found is not null)
        {
            await RecordCompletedAsync(claim, idOf(found));
            return new ClaimedWrite<T>(SubscribeOutcome.Created, found, idOf(found));
        }

        await _claims.TryUpdateAsync(claim, c => c.MarkUnknown(), CancellationToken.None);
        _logger.LogWarning(
            "Billing write {Reference} ({Kind}) has an unknown outcome; the claim is kept and will be settled by the next request.",
            claim.Reference, claim.Kind);
        return new ClaimedWrite<T>(SubscribeOutcome.Pending, null, null);
    }

    /// <summary>A re-read on its own short budget, independent of the request's (possibly expired) token.</summary>
    private async Task<T?> TryFindAsync<T>(Func<CancellationToken, Task<T?>> find)
        where T : class
    {
        using var reconcile = new CancellationTokenSource(_settings.ReconcileBudget);
        try
        {
            return await find(reconcile.Token);
        }
        catch (BillingProviderException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private async Task RecordCompletedAsync(BillingClaim claim, int providerId)
    {
        // Never cancelled: the provider already holds the record, losing the note of it only costs a re-read.
        var recorded = await _claims.TryUpdateAsync(claim, c => c.Complete(providerId, _time.GetUtcNow()), CancellationToken.None);
        if (!recorded)
        {
            _logger.LogWarning(
                "Billing claim {Reference} changed hands before provider id {ProviderId} could be recorded; the next request re-reads the provider.",
                claim.Reference, providerId);
        }
    }

    /// <summary>Polls the stored claim until it is released, completed or re-claimed. False when the wait ran out.</summary>
    private async Task<bool> WaitForClaimToChangeAsync(BillingClaim seen, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + _settings.SettlementWait;
        while (_time.GetUtcNow() < deadline)
        {
            await Task.Delay(_settings.SettlementPollInterval, _time, ct);

            var current = await _claims.FindAsync(seen.Reference, ct);
            if (current is null || current.State == BillingClaimState.Completed || current.ClaimToken != seen.ClaimToken)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// After the provider refused a subscription: if it no longer holds the customer the local claim vouches
    /// for, forget that claim so the next attempt recreates the customer instead of failing the same way.
    /// </summary>
    private async Task ForgetCustomerIfGoneAsync(string customerReference)
    {
        using var reconcile = new CancellationTokenSource(_settings.ReconcileBudget);
        try
        {
            if (await _gateway.FindCustomerByReferenceAsync(customerReference, reconcile.Token) is not null)
            {
                return;
            }

            var claim = await _claims.FindAsync(customerReference, CancellationToken.None);
            if (claim is not null)
            {
                await _claims.ReleaseAsync(claim, CancellationToken.None);
            }
        }
        catch (BillingProviderException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// The one place the total time bound lives: every provider call of a request shares this token, so the
    /// caller gets an answer within <see cref="SubscriptionServiceSettings.RequestBudget"/> however many
    /// calls and retries the request needs.
    /// </summary>
    private async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken callerToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(_settings.RequestBudget);
        try
        {
            return await operation(budget.Token);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            // Our own budget fired, not the caller: that is a provider timeout, not a cancellation.
            throw new BillingProviderException(BillingFailureKind.Timeout, "The billing provider did not answer in time. Please try again.");
        }
    }

    private static NewBillingCustomer NewCustomer(Subscriber subscriber, string customerReference)
    {
        var at = subscriber.Email.IndexOf('@');
        var firstName = (at > 0 ? subscriber.Email[..at] : subscriber.Email).Trim();
        if (firstName.Length == 0)
        {
            firstName = PlaceholderLastName;
        }

        return new NewBillingCustomer(customerReference, firstName, PlaceholderLastName, subscriber.Email);
    }

    private sealed record ClaimedWrite<T>(SubscribeOutcome Outcome, T? Value, int? ProviderId)
        where T : class;
}
