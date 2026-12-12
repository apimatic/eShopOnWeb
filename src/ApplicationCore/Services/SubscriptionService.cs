using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// The subscribe flow. The billing system is the system of record for customers and subscriptions; this service
/// only keeps the claims that stop a double-click (or any repeated request) from creating a second customer or
/// a second subscription, and the links that make the next request cheap.
/// </summary>
/// <remarks>
/// Every billing write follows one order: <b>claim</b> (a primary-key insert in our own store, refused for a
/// second caller) → <b>reconcile</b> (look the record up by its deterministic reference, in case an earlier
/// attempt landed) → <b>write</b> → <b>record the result</b>. A claim is released when the billing system
/// definitely did not act, and kept as <see cref="BillingClaimStatus.OutcomeUnknown"/> when it may have.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private readonly ISubscriptionBillingGateway _gateway;
    private readonly ISubscriptionClaimStore _claims;
    private readonly ISubscriberDirectory _subscribers;
    private readonly SubscriptionBillingSettings _settings;
    private readonly TimeProvider _clock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(
        ISubscriptionBillingGateway gateway,
        ISubscriptionClaimStore claims,
        ISubscriberDirectory subscribers,
        SubscriptionBillingSettings settings,
        TimeProvider clock,
        IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _subscribers = subscribers;
        _settings = settings;
        _clock = clock;
        _logger = logger;
    }

    public Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken) =>
        WithinBudgetAsync(_settings.ReadBudget, token => _gateway.GetPlanCatalogAsync(token), cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new PlanNotOfferedException("A plan handle is required.");
        }

        return WithinBudgetAsync(_settings.SubscribeBudget, token => SubscribeCoreAsync(userName, planHandle.Trim(), token), cancellationToken);
    }

    public Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        return WithinBudgetAsync(_settings.ReadBudget, token => GetSubscriptionsCoreAsync(userName, token), cancellationToken);
    }

    private async Task<SubscribeResult> SubscribeCoreAsync(string userName, string planHandle, CancellationToken token)
    {
        var subscriber = await _subscribers.FindByUserNameAsync(userName, token) ?? throw new SubscriberNotFoundException();

        // Cross-operation invariant: the plan must be one the configured product family offers right now.
        var catalog = await _gateway.GetPlanCatalogAsync(token);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new PlanNotOfferedException(catalog.IsTruncated
                ? $"Plan '{planHandle}' could not be found in the available plans."
                : $"Plan '{planHandle}' is not offered. Use GET /api/subscription-plans for the available plans.");
        }
        if (plan.RequiresPaymentMethod)
        {
            throw new PlanNotOfferedException($"Plan '{planHandle}' requires a payment method on file, which this storefront does not collect yet.");
        }

        var billingCustomerId = await EnsureCustomerAsync(subscriber, token);

        // Claim: one enrollment per shopper per product family. The primary key refuses a second caller.
        var now = _clock.GetUtcNow();
        var enrollment = new SubscriptionEnrollment(subscriber.CustomerReference, catalog.ProductFamilyHandle, billingCustomerId, plan.Handle, now, _settings.ClaimLease);
        if (!await _claims.TryAddAsync(enrollment, token))
        {
            var existing = await _claims.FindEnrollmentAsync(enrollment.EnrollmentKey, token)
                ?? throw new DuplicateException("A subscription request for this account was just processed. Please retry.");

            if (existing.IsCompleted)
            {
                return await ReturnExistingSubscriptionAsync(existing, plan.Handle, token);
            }

            if (!existing.TryTakeOver(plan.Handle, now, _settings.ClaimLease) || !await _claims.TryUpdateAsync(existing, token))
            {
                throw new DuplicateException("A subscription request for this account is already in progress. Please retry shortly.");
            }

            _logger.LogInformation("Took over unsettled subscription enrollment {EnrollmentKey} (reference {SubscriptionReference}); reconciling before any write.",
                existing.EnrollmentKey, existing.SubscriptionReference);
            enrollment = existing;
        }

        try
        {
            // Reconcile: an earlier attempt (lost response, crash, restart of an in-memory store) may already have
            // created this subscription under the same deterministic reference.
            var found = await _gateway.FindSubscriptionByReferenceAsync(enrollment.SubscriptionReference, billingCustomerId, token);
            if (found is not null)
            {
                await RecordSubscribedAsync(enrollment, found);
                EnsureSamePlan(found, plan.Handle);
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, found, enrollment.SubscriptionReference);
            }

            var created = await _gateway.CreateSubscriptionAsync(billingCustomerId, plan.Handle, enrollment.SubscriptionReference, token);
            await RecordSubscribedAsync(enrollment, created);
            _logger.LogInformation("Created subscription {SubscriptionId} (reference {SubscriptionReference}) on plan {PlanHandle} in state {State}.",
                created.Id, enrollment.SubscriptionReference, plan.Handle, created.State);
            return new SubscribeResult(SubscribeOutcome.Created, created, enrollment.SubscriptionReference);
        }
        catch (BillingOutcomeUnknownException ex)
        {
            // The write may have landed. Keep the claim, marked unknown: the next subscribe (or my-subscriptions)
            // call re-reads by reference and settles it before anything is written again.
            enrollment.MarkOutcomeUnknown(_clock.GetUtcNow());
            await _claims.TryUpdateAsync(enrollment, CancellationToken.None);
            _logger.LogWarning("Subscription {SubscriptionReference} outcome is unknown and will be reconciled on the next request: {Reason}",
                ex.Reference, ex.Message);
            return new SubscribeResult(SubscribeOutcome.PendingConfirmation, null, enrollment.SubscriptionReference);
        }
        catch (Exception ex) when (ex is not SubscriptionConflictException)
        {
            // The billing system definitely did not create the subscription (refused, unreachable before the write,
            // or cancelled before the write). Releasing is always safe: the reference is deterministic and is
            // re-read before any later write.
            await _claims.RemoveAsync(enrollment, CancellationToken.None);
            throw;
        }
    }

    private async Task<SubscribeResult> ReturnExistingSubscriptionAsync(SubscriptionEnrollment existing, string requestedPlanHandle, CancellationToken token)
    {
        var current = await _gateway.FindSubscriptionByReferenceAsync(existing.SubscriptionReference, existing.BillingCustomerId, token);
        if (current is null)
        {
            // Our record says subscribed but the billing system no longer has it (removed on the billing side).
            // Drop the stale record so the shopper can subscribe again.
            _logger.LogWarning("Enrollment {EnrollmentKey} points at subscription reference {SubscriptionReference} which the billing system no longer returns; releasing it.",
                existing.EnrollmentKey, existing.SubscriptionReference);
            await _claims.RemoveAsync(existing, CancellationToken.None);
            throw new DuplicateException("Your previous subscription could not be found in the billing system. Please retry.");
        }

        EnsureSamePlan(current, requestedPlanHandle);
        return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, current, existing.SubscriptionReference);
    }

    private static void EnsureSamePlan(BillingSubscription subscription, string requestedPlanHandle)
    {
        if (subscription.PlanHandle is not null && !string.Equals(subscription.PlanHandle, requestedPlanHandle, StringComparison.Ordinal))
        {
            throw new SubscriptionConflictException(
                $"You already have a '{subscription.PlanName ?? subscription.PlanHandle}' subscription (state: {subscription.State}). Changing plans is not supported yet.");
        }
    }

    private async Task RecordSubscribedAsync(SubscriptionEnrollment enrollment, BillingSubscription subscription)
    {
        enrollment.MarkSubscribed(subscription.Id, subscription.PlanHandle, _clock.GetUtcNow());
        // The billing system has acted: record it even if the caller has gone away.
        if (!await _claims.TryUpdateAsync(enrollment, CancellationToken.None))
        {
            _logger.LogWarning("Enrollment {EnrollmentKey} changed concurrently while recording subscription {SubscriptionId}; the next request reconciles it by reference.",
                enrollment.EnrollmentKey, subscription.Id);
        }
    }

    /// <summary>
    /// Returns the billing customer id for the shopper, creating the billing customer at most once.
    /// </summary>
    private async Task<int> EnsureCustomerAsync(Subscriber subscriber, CancellationToken token)
    {
        var now = _clock.GetUtcNow();
        var link = new BillingCustomerLink(subscriber.CustomerReference, now, _settings.ClaimLease);
        if (!await _claims.TryAddAsync(link, token))
        {
            var existing = await _claims.FindCustomerLinkAsync(subscriber.CustomerReference, token)
                ?? throw new DuplicateException("Your billing account was just being set up. Please retry.");

            if (existing.IsCompleted && existing.BillingCustomerId is int linkedId)
            {
                return linkedId;
            }

            if (!existing.TryTakeOver(now, _settings.ClaimLease) || !await _claims.TryUpdateAsync(existing, token))
            {
                throw new DuplicateException("Your billing account is being set up by another request. Please retry shortly.");
            }

            link = existing;
        }

        try
        {
            // Reconcile first: the customer may already exist (earlier attempt, restart, another storefront instance).
            var customer = await _gateway.FindCustomerByReferenceAsync(subscriber.CustomerReference, token);
            if (customer is null)
            {
                customer = await _gateway.CreateCustomerAsync(BuildNewCustomer(subscriber), token);
                _logger.LogInformation("Created billing customer {BillingCustomerId} for reference {CustomerReference}.", customer.Id, subscriber.CustomerReference);
            }

            link.MarkLinked(customer.Id, _clock.GetUtcNow());
            await _claims.TryUpdateAsync(link, CancellationToken.None);
            return customer.Id;
        }
        catch (BillingOutcomeUnknownException ex)
        {
            link.MarkOutcomeUnknown(_clock.GetUtcNow());
            await _claims.TryUpdateAsync(link, CancellationToken.None);
            _logger.LogWarning("Billing customer {CustomerReference} outcome is unknown and will be reconciled on the next request: {Reason}",
                ex.Reference, ex.Message);
            throw new BillingUnavailableException("Your billing account could not be confirmed yet. Please retry shortly.", isTransient: true, innerException: ex);
        }
        catch
        {
            // Definitely not created. Safe to release: the reference is deterministic and is looked up before any create.
            await _claims.RemoveAsync(link, CancellationToken.None);
            throw;
        }
    }

    private static NewBillingCustomer BuildNewCustomer(Subscriber subscriber)
    {
        // eShopOnWeb accounts carry no personal names; the billing system requires first and last name.
        var at = subscriber.Email.IndexOf('@');
        var firstName = at > 0 ? subscriber.Email[..at] : subscriber.UserName;
        return new NewBillingCustomer(subscriber.CustomerReference, subscriber.Email, firstName, "eShopOnWeb");
    }

    private async Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsCoreAsync(string userName, CancellationToken token)
    {
        var subscriber = await _subscribers.FindByUserNameAsync(userName, token) ?? throw new SubscriberNotFoundException();

        var link = await _claims.FindCustomerLinkAsync(subscriber.CustomerReference, token);
        var billingCustomerId = link is { IsCompleted: true } ? link.BillingCustomerId : null;
        if (billingCustomerId is null)
        {
            // Never create on a read: a shopper with no billing customer simply has no subscriptions.
            billingCustomerId = (await _gateway.FindCustomerByReferenceAsync(subscriber.CustomerReference, token))?.Id;
            if (billingCustomerId is null)
            {
                return Array.Empty<BillingSubscription>();
            }
        }

        var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(billingCustomerId.Value, token);
        await SettleUnconfirmedEnrollmentsAsync(subscriber.CustomerReference, subscriptions, token);
        return subscriptions;
    }

    /// <summary>
    /// Sweep: an enrollment whose write outcome was unknown is settled as soon as the billing system lists a
    /// subscription carrying its reference.
    /// </summary>
    private async Task SettleUnconfirmedEnrollmentsAsync(string customerReference, IReadOnlyList<BillingSubscription> subscriptions, CancellationToken token)
    {
        var now = _clock.GetUtcNow();
        var enrollments = await _claims.ListEnrollmentsAsync(customerReference, token);
        foreach (var enrollment in enrollments.Where(e => !e.IsCompleted && !e.IsHeldByLiveRequest(now)))
        {
            var match = subscriptions.FirstOrDefault(s => string.Equals(s.Reference, enrollment.SubscriptionReference, StringComparison.Ordinal));
            if (match is not null)
            {
                await RecordSubscribedAsync(enrollment, match);
                _logger.LogInformation("Settled unconfirmed enrollment {EnrollmentKey} as subscription {SubscriptionId}.", enrollment.EnrollmentKey, match.Id);
            }
        }
    }

    /// <summary>
    /// The single home of the caller-facing time budget: every billing call the operation makes shares one
    /// deadline, linked to the caller's own cancellation.
    /// </summary>
    private static async Task<T> WithinBudgetAsync<T>(TimeSpan budget, Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(budget);
        try
        {
            return await operation(cts.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingUnavailableException("The billing system did not respond in time. Please try again.", isTransient: true, innerException: ex);
        }
    }
}
