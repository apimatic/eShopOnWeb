using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>Timing rules for settling enrollments whose outcome is not yet known.</summary>
public sealed record SubscriptionSettlementPolicy
{
    /// <summary>
    /// How long a claim may stay in an in-flight state before the request holding it is presumed dead.
    /// Must exceed the longest a subscribe request can run (its total billing budget plus reconciliation).
    /// </summary>
    public TimeSpan InFlightLimit { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long after an ambiguous subscription create a "not found" re-read is accepted as proof that the
    /// create never landed. Before that, a late-arriving create could still appear.
    /// </summary>
    public TimeSpan NotFoundIsFinalAfter { get; init; } = TimeSpan.FromMinutes(2);
}

/// <summary>
/// Orchestrates the subscribe flow: validate the plan against the offered catalog → take the local claim
/// (primary-key insert) → ensure the billing customer → create (or adopt) the subscription → record it.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-";
    private const string SubscriptionReferencePrefix = "eshop-sub-";
    private const int MaxClaimAttempts = 2;

    private readonly ISubscriptionBillingGateway _gateway;
    private readonly ISubscriptionEnrollmentStore _store;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _clock;
    private readonly SubscriptionSettlementPolicy _policy;

    public SubscriptionService(ISubscriptionBillingGateway gateway, ISubscriptionEnrollmentStore store,
        IAppLogger<SubscriptionService> logger, TimeProvider clock, SubscriptionSettlementPolicy policy)
    {
        _gateway = gateway;
        _store = store;
        _logger = logger;
        _clock = clock;
        _policy = policy;
    }

    public Task<BillingPlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        _gateway.ListPlansAsync(cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new InvalidSubscriptionPlanException(planHandle ?? string.Empty);
        }
        planHandle = planHandle.Trim();

        // Cross-operation invariant: the plan must be one this application offers (the configured family),
        // not merely any product handle that exists on the billing site.
        var catalog = await _gateway.ListPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (catalog.IsPartial)
            {
                throw new BillingUnavailableException(
                    "The plan catalog could not be read completely, so the plan cannot be validated right now.");
            }
            throw new InvalidSubscriptionPlanException(planHandle);
        }

        var userKey = NormalizeUserKey(subscriber.UserName);

        for (var attempt = 0; attempt < MaxClaimAttempts; attempt++)
        {
            var claim = SubscriptionEnrollment.Claim(userKey, CustomerReferencePrefix + userKey,
                SubscriptionReferencePrefix + userKey, plan.Handle, _clock.GetUtcNow());

            if (await _store.TryClaimAsync(claim, cancellationToken))
            {
                return await EnrollAsync(claim, subscriber, plan, cancellationToken);
            }

            var existing = await _store.GetAsync(userKey, cancellationToken);
            if (existing is null)
            {
                continue; // released between our insert and our read — claim again
            }

            var resolved = await ResolveExistingAsync(existing, plan, cancellationToken);
            if (resolved is not null)
            {
                return resolved;
            }
            // The existing row was proven stale and released — claim again.
        }

        throw new SubscriptionConflictException("A subscription request for this account is already in progress.");
    }

    public async Task<MySubscriptionsResult> GetMySubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        var userKey = NormalizeUserKey(subscriber.UserName);

        var enrollment = await _store.GetAsync(userKey, cancellationToken);
        var pending = false;
        if (enrollment is not null && enrollment.NeedsSettlement(_clock.GetUtcNow(), _policy.InFlightLimit))
        {
            var (settled, _) = await SettleAsync(enrollment, cancellationToken);
            pending = settled == SettlementOutcome.StillUnknown;
            if (settled == SettlementOutcome.Released)
            {
                enrollment = null;
            }
        }
        else if (enrollment is not null && enrollment.State != SubscriptionEnrollmentState.Active)
        {
            pending = true; // a subscribe request is in flight right now
        }

        var customerId = enrollment?.BillingCustomerId;
        if (customerId is null)
        {
            var customer = await _gateway.FindCustomerByReferenceAsync(CustomerReferencePrefix + userKey,
                cancellationToken);
            customerId = customer?.Id;
        }

        if (customerId is null)
        {
            return new MySubscriptionsResult(Array.Empty<BillingSubscription>(), pending);
        }

        var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(customerId.Value, cancellationToken);
        return new MySubscriptionsResult(subscriptions, pending);
    }

    private async Task<SubscribeResult> EnrollAsync(SubscriptionEnrollment claim, Subscriber subscriber,
        BillingPlan plan, CancellationToken cancellationToken)
    {
        try
        {
            var customer = await _gateway.FindCustomerByReferenceAsync(claim.CustomerReference, cancellationToken)
                ?? await _gateway.CreateCustomerAsync(BuildNewCustomer(subscriber, claim.CustomerReference),
                    cancellationToken);

            claim.LinkCustomer(customer.Id, _clock.GetUtcNow());
            await _store.SaveAsync(claim, CancellationToken.None);

            // Reconcile before creating: a subscription created earlier under this shopper's reference (e.g.
            // before a restart wiped the local store) is adopted instead of duplicated.
            var subscription = await _gateway.FindSubscriptionByReferenceAsync(claim.SubscriptionReference,
                cancellationToken);
            var status = SubscribeStatus.AlreadySubscribed;

            if (subscription is null)
            {
                claim.MarkSubscriptionRequested(_clock.GetUtcNow());
                await _store.SaveAsync(claim, CancellationToken.None);

                subscription = await _gateway.CreateSubscriptionAsync(customer.Id, plan.Handle,
                    claim.SubscriptionReference, cancellationToken);
                status = SubscribeStatus.Created;
            }

            claim.Activate(subscription.Id, subscription.CustomerId ?? customer.Id, subscription.PlanHandle,
                _clock.GetUtcNow());
            await _store.SaveAsync(claim, CancellationToken.None);

            _logger.LogInformation("Subscription {SubscriptionId} for {UserRef} is {State} ({Status}).",
                subscription.Id, LogRedaction.Fingerprint(claim.UserKey), subscription.State, status);

            if (status == SubscribeStatus.AlreadySubscribed)
            {
                EnsureSamePlan(subscription, plan);
            }
            return new SubscribeResult(status, subscription);
        }
        catch (BillingOutcomeUnknownException)
        {
            claim.MarkOutcomeUnknown(_clock.GetUtcNow());
            await _store.SaveAsync(claim, CancellationToken.None);
            _logger.LogWarning("Subscription create for {UserRef} has an unknown outcome; it will be settled by reference {Reference}.",
                LogRedaction.Fingerprint(claim.UserKey), LogRedaction.Fingerprint(claim.SubscriptionReference));
            return new SubscribeResult(SubscribeStatus.Pending, null);
        }
        catch (Exception ex) when (claim.State == SubscriptionEnrollmentState.SubscriptionRequested
                                   && ex is not (BillingRejectedException or BillingUnavailableException))
        {
            // Anything other than a definite refusal after the create was sent: it may have landed, so keep
            // the claim (as unknown) for settlement instead of releasing it.
            claim.MarkOutcomeUnknown(_clock.GetUtcNow());
            await _store.SaveAsync(claim, CancellationToken.None);
            throw;
        }
        catch (Exception) when (claim.State != SubscriptionEnrollmentState.Active)
        {
            // Definite failure before anything was created (or proven not created): release the claim so
            // the shopper can try again. Anything that may have landed surfaced as unknown above instead.
            await _store.ReleaseAsync(claim, CancellationToken.None);
            throw;
        }
    }

    private async Task<SubscribeResult?> ResolveExistingAsync(SubscriptionEnrollment existing, BillingPlan plan,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        if (existing.State == SubscriptionEnrollmentState.Active)
        {
            var current = await _gateway.FindSubscriptionByReferenceAsync(existing.SubscriptionReference,
                cancellationToken);
            if (current is null)
            {
                // The provider no longer has it (removed out-of-band): the local record is stale.
                _logger.LogWarning("Enrollment for {UserRef} is active locally but the provider has no subscription {Reference}; releasing.",
                    LogRedaction.Fingerprint(existing.UserKey), LogRedaction.Fingerprint(existing.SubscriptionReference));
                await _store.ReleaseAsync(existing, CancellationToken.None);
                return null;
            }
            EnsureSamePlan(current, plan);
            return new SubscribeResult(SubscribeStatus.AlreadySubscribed, current);
        }

        if (!existing.NeedsSettlement(now, _policy.InFlightLimit))
        {
            throw new SubscriptionConflictException("A subscription request for this account is already in progress.");
        }

        var (outcome, settled) = await SettleAsync(existing, cancellationToken);
        switch (outcome)
        {
            case SettlementOutcome.Activated:
                EnsureSamePlan(settled!, plan);
                return new SubscribeResult(SubscribeStatus.AlreadySubscribed, settled);
            case SettlementOutcome.Released:
                return null;
            default:
                return new SubscribeResult(SubscribeStatus.Pending, null);
        }
    }

    private enum SettlementOutcome
    {
        Activated,
        Released,
        StillUnknown,
    }

    /// <summary>
    /// Settles an enrollment whose outcome is unknown (or whose request died) by re-reading the provider by
    /// the subscription reference that was sent.
    /// </summary>
    private async Task<(SettlementOutcome Outcome, BillingSubscription? Subscription)> SettleAsync(SubscriptionEnrollment enrollment,
        CancellationToken cancellationToken)
    {
        BillingSubscription? found;
        try
        {
            found = await _gateway.FindSubscriptionByReferenceAsync(enrollment.SubscriptionReference,
                cancellationToken);
        }
        catch (BillingUnavailableException)
        {
            return (SettlementOutcome.StillUnknown, null);
        }

        var now = _clock.GetUtcNow();
        if (found is not null)
        {
            enrollment.Activate(found.Id, found.CustomerId, found.PlanHandle, now);
            await _store.SaveAsync(enrollment, CancellationToken.None);
            _logger.LogInformation("Settled enrollment for {UserRef}: subscription {SubscriptionId} exists.",
                LogRedaction.Fingerprint(enrollment.UserKey), found.Id);
            return (SettlementOutcome.Activated, found);
        }

        // Not found. Before a create was ever sent, that is final. After a create was sent, only once
        // enough time has passed that a late-arriving create can no longer appear.
        var createWasSent = enrollment.State is SubscriptionEnrollmentState.SubscriptionRequested
            or SubscriptionEnrollmentState.OutcomeUnknown;
        if (!createWasSent || now - enrollment.UpdatedAt >= _policy.NotFoundIsFinalAfter)
        {
            await _store.ReleaseAsync(enrollment, CancellationToken.None);
            _logger.LogInformation("Settled enrollment for {UserRef}: no subscription {Reference} exists; claim released.",
                LogRedaction.Fingerprint(enrollment.UserKey), LogRedaction.Fingerprint(enrollment.SubscriptionReference));
            return (SettlementOutcome.Released, null);
        }

        return (SettlementOutcome.StillUnknown, null);
    }

    private static void EnsureSamePlan(BillingSubscription subscription, BillingPlan requested)
    {
        if (subscription.PlanHandle is not null
            && !string.Equals(subscription.PlanHandle, requested.Handle, StringComparison.Ordinal))
        {
            throw new SubscriptionConflictException(
                $"This account is already subscribed to '{subscription.PlanHandle}'. Changing plans is not supported.");
        }
    }

    public static string NormalizeUserKey(string userName)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        return userName.Trim().ToLowerInvariant();
    }

    public static NewBillingCustomer BuildNewCustomer(Subscriber subscriber, string reference)
    {
        var email = string.IsNullOrWhiteSpace(subscriber.Email) ? subscriber.UserName.Trim() : subscriber.Email.Trim();
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);

        string first, last;
        if (parts.Length >= 2)
        {
            first = Capitalize(parts[0]);
            last = Capitalize(string.Join(" ", parts.Skip(1)));
        }
        else
        {
            first = Capitalize(parts.Length == 1 ? parts[0] : "eShop");
            last = "Customer"; // the provider requires a last name and eShop users have none
        }

        return new NewBillingCustomer(first, last, email, reference);
    }

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpper(value[0], CultureInfo.InvariantCulture) + value[1..];
}
