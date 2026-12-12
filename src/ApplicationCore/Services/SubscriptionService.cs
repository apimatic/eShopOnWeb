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

/// <summary>
/// The Subscribe flow. Order for every enrollment: validate the plan against the provider's catalog →
/// <b>claim</b> (insert the enrollment row; the primary key refuses a second claim for the same shopper) →
/// ensure the billing customer → create the subscription → record the result. A claim is released when the
/// provider definitely did not create anything, and kept as <see cref="SubscriptionEnrollmentStatus.Unknown"/>
/// when it might have.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private readonly ISubscriptionBillingGateway _gateway;
    private readonly ISubscriptionEnrollmentStore _store;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _clock;
    private readonly SubscriptionServiceOptions _options;

    public SubscriptionService(
        ISubscriptionBillingGateway gateway,
        ISubscriptionEnrollmentStore store,
        IAppLogger<SubscriptionService> logger,
        TimeProvider clock,
        SubscriptionServiceOptions options)
    {
        _gateway = gateway;
        _store = store;
        _logger = logger;
        _clock = clock;
        _options = options;
    }

    /// <summary>
    /// The stable key for a shopper: the identity user name, case-folded (ASP.NET Identity treats user names
    /// case-insensitively, and the token carries the name as typed at sign-in). Used as the claim's primary key
    /// and as the billing customer's reference, so it must be identical across runs.
    /// </summary>
    public static string NormalizeUserKey(string userName) => userName.Trim().ToLowerInvariant();

    public async Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = StartBudget(cancellationToken);
        try
        {
            return await _gateway.ListPlansAsync(budget.Token);
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw BudgetExceeded(ex);
        }
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string email, string planHandle,
        CancellationToken cancellationToken)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(email, nameof(email));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var userKey = NormalizeUserKey(userName);
        using var budget = StartBudget(cancellationToken);
        try
        {
            return await SubscribeCoreAsync(userKey, email.Trim(), planHandle.Trim(), allowReclaim: true, budget.Token);
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw BudgetExceeded(ex);
        }
    }

    public async Task<MySubscriptionsResult> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        var userKey = NormalizeUserKey(userName);

        using var budget = StartBudget(cancellationToken);
        try
        {
            var enrollment = await _store.GetAsync(userKey, budget.Token);
            if (enrollment is not null && NeedsSettling(enrollment))
            {
                enrollment = await SettleAsync(enrollment, budget.Token);
            }

            var hasPending = enrollment?.Status is SubscriptionEnrollmentStatus.Pending or SubscriptionEnrollmentStatus.Unknown;

            // The customer id comes from this shopper's own claim row, or from the provider lookup by this shopper's
            // own reference (the local row does not survive a restart of an in-memory deployment). Never from input.
            var customerId = enrollment?.BillingCustomerId ?? await _gateway.FindCustomerIdAsync(userKey, budget.Token);
            if (customerId is null)
            {
                return new MySubscriptionsResult(Array.Empty<BillingSubscription>(), hasPending);
            }

            var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(customerId.Value, budget.Token);
            return new MySubscriptionsResult(
                subscriptions.OrderByDescending(s => s.CreatedAt).ToList(),
                hasPending);
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw BudgetExceeded(ex);
        }
    }

    private async Task<SubscribeResult> SubscribeCoreAsync(string userKey, string email, string planHandle,
        bool allowReclaim, CancellationToken token)
    {
        // Cross-operation invariant: the handle must be one the configured family's listing returned (exact match).
        var catalog = await _gateway.ListPlansAsync(token);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (catalog.IsPartial)
            {
                throw new BillingProviderException(BillingFailureKind.Unavailable,
                    "The plan list could not be read completely, so the requested plan cannot be confirmed. Try again later.");
            }
            throw new SubscriptionPlanNotFoundException(planHandle);
        }
        if (plan.RequiresPaymentMethod == true)
        {
            throw new BillingProviderException(BillingFailureKind.Rejected,
                $"Plan '{plan.Handle}' requires a payment method, which this store cannot collect yet.");
        }

        // Claim before any billing write: the store's primary key refuses a second claim for the same shopper.
        var enrollment = new SubscriptionEnrollment(userKey, plan.Handle, NewSubscriptionReference(), _clock.GetUtcNow());
        if (await _store.TryClaimAsync(enrollment, token))
        {
            _logger.LogInformation("Subscription claim taken (reference {SubscriptionReference}, plan {PlanHandle}).",
                enrollment.SubscriptionReference, plan.Handle);
            return await EnrollAsync(enrollment, plan, email, token);
        }

        var existing = await _store.GetAsync(userKey, token);
        if (existing is null)
        {
            // The competing claim was released between our insert and our read.
            if (allowReclaim)
            {
                return await SubscribeCoreAsync(userKey, email, planHandle, allowReclaim: false, token);
            }
            throw new BillingProviderException(BillingFailureKind.Unavailable,
                "Another enrollment for this account is being processed. Try again shortly.");
        }

        _logger.LogWarning("Duplicate subscribe refused by claim (existing reference {SubscriptionReference}, status {Status}).",
            existing.SubscriptionReference, existing.Status);
        return await ResolveExistingClaimAsync(existing, plan, email, allowReclaim, token);
    }

    private async Task<SubscribeResult> EnrollAsync(SubscriptionEnrollment enrollment, SubscriptionPlan plan, string email,
        CancellationToken token)
    {
        BillingSubscription created;
        try
        {
            var customerId = await _gateway.EnsureCustomerAsync(BuildCustomerProfile(enrollment.UserKey, email), token);
            enrollment.AttachCustomer(customerId, _clock.GetUtcNow());
            await _store.UpdateAsync(enrollment, CancellationToken.None);

            // The provider is the system of record: if this customer already holds a live subscription (for example
            // the local claim was lost when an in-memory deployment restarted), adopt it rather than create another.
            var live = (await _gateway.ListCustomerSubscriptionsAsync(customerId, token))
                .Where(s => !s.IsTerminated)
                .OrderByDescending(s => s.CreatedAt)
                .ToList();
            if (live.Count > 0)
            {
                var samePlan = live.FirstOrDefault(s => string.Equals(s.PlanHandle, plan.Handle, StringComparison.Ordinal));
                var adopted = samePlan ?? live[0];
                enrollment.Activate(adopted.Id, adopted.PlanHandle ?? plan.Handle, adopted.Reference, _clock.GetUtcNow());
                await _store.UpdateAsync(enrollment, CancellationToken.None);
                _logger.LogInformation("Adopted existing billing subscription {SubscriptionId} instead of creating one.", adopted.Id);

                if (samePlan is null)
                {
                    throw new DuplicateException($"You already have a subscription to plan '{adopted.PlanHandle}'.");
                }
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, samePlan, plan.Handle);
            }

            created = await _gateway.CreateSubscriptionAsync(customerId, plan.Handle, enrollment.SubscriptionReference, token);
        }
        catch (BillingOutcomeUnknownException ex)
        {
            // The create may have landed: keep the claim (it blocks a duplicate) and settle by reference later.
            enrollment.MarkOutcomeUnknown(_clock.GetUtcNow());
            await _store.UpdateAsync(enrollment, CancellationToken.None);
            _logger.LogWarning("Subscription create outcome unknown (reference {SubscriptionReference}); will settle by reference. {Reason}",
                enrollment.SubscriptionReference, ex.Message);
            return new SubscribeResult(SubscribeOutcome.Pending, null, plan.Handle);
        }
        catch (DuplicateException)
        {
            throw; // the claim now records the adopted subscription; keep it.
        }
        catch (Exception)
        {
            // A definite failure: the provider did not create a subscription. Release the claim so the shopper can retry.
            await _store.ReleaseAsync(enrollment, CancellationToken.None);
            throw;
        }

        enrollment.Activate(created.Id, plan.Handle, created.Reference ?? enrollment.SubscriptionReference, _clock.GetUtcNow());
        await _store.UpdateAsync(enrollment, CancellationToken.None);
        _logger.LogInformation("Subscription {SubscriptionId} created (reference {SubscriptionReference}, state {State}).",
            created.Id, enrollment.SubscriptionReference, created.State);
        return new SubscribeResult(SubscribeOutcome.Created, created, plan.Handle);
    }

    private async Task<SubscribeResult> ResolveExistingClaimAsync(SubscriptionEnrollment existing, SubscriptionPlan plan,
        string email, bool allowReclaim, CancellationToken token)
    {
        if (NeedsSettling(existing))
        {
            var settled = await SettleAsync(existing, token);
            if (settled is null)
            {
                // Settled as "never created" and released: take a fresh claim (once).
                if (allowReclaim)
                {
                    return await SubscribeCoreAsync(existing.UserKey, email, plan.Handle, allowReclaim: false, token);
                }
                throw new BillingProviderException(BillingFailureKind.Unavailable,
                    "A previous enrollment for this account was just cleared. Try again.");
            }
            existing = settled;
        }

        switch (existing.Status)
        {
            case SubscriptionEnrollmentStatus.Active:
                if (!string.Equals(existing.PlanHandle, plan.Handle, StringComparison.Ordinal))
                {
                    throw new DuplicateException($"You already have a subscription to plan '{existing.PlanHandle}'.");
                }
                var current = existing.BillingSubscriptionId is int id
                    ? await _gateway.ReadSubscriptionAsync(id, token)
                    : await _gateway.FindSubscriptionByReferenceAsync(existing.SubscriptionReference, token);
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, current, existing.PlanHandle);

            default:
                // Pending (another request is enrolling right now) or Unknown (still being settled): report it as
                // pending — never as failed, never as a second enrollment.
                if (!string.Equals(existing.PlanHandle, plan.Handle, StringComparison.Ordinal))
                {
                    throw new DuplicateException(
                        $"An enrollment in plan '{existing.PlanHandle}' is already being processed for this account.");
                }
                return new SubscribeResult(SubscribeOutcome.Pending, null, existing.PlanHandle);
        }
    }

    /// <summary>An Unknown outcome, or a Pending claim whose request evidently died (older than the lease).</summary>
    private bool NeedsSettling(SubscriptionEnrollment enrollment) =>
        enrollment.Status == SubscriptionEnrollmentStatus.Unknown ||
        (enrollment.Status == SubscriptionEnrollmentStatus.Pending && enrollment.IsOlderThan(_options.ClaimLease, _clock.GetUtcNow()));

    /// <summary>
    /// Settles an unknown/abandoned enrollment against the provider by its saved subscription reference.
    /// Returns the (possibly now Active) enrollment, or null when it was released as "never created".
    /// </summary>
    private async Task<SubscriptionEnrollment?> SettleAsync(SubscriptionEnrollment enrollment, CancellationToken token)
    {
        BillingSubscription? found;
        try
        {
            found = await _gateway.FindSubscriptionByReferenceAsync(enrollment.SubscriptionReference, token);
        }
        catch (BillingProviderException ex)
        {
            _logger.LogWarning("Could not settle enrollment {SubscriptionReference} yet: {Reason}",
                enrollment.SubscriptionReference, ex.Message);
            return enrollment;
        }

        var now = _clock.GetUtcNow();
        if (found is not null)
        {
            enrollment.Activate(found.Id, found.PlanHandle ?? enrollment.PlanHandle, found.Reference, now);
            await _store.UpdateAsync(enrollment, CancellationToken.None);
            _logger.LogInformation("Settled enrollment {SubscriptionReference}: subscription {SubscriptionId} exists.",
                enrollment.SubscriptionReference, found.Id);
            return enrollment;
        }

        // Not found. Only conclusive once the lease has passed — a create sent moments ago may still land.
        if (enrollment.IsOlderThan(_options.ClaimLease, now))
        {
            await _store.ReleaseAsync(enrollment, CancellationToken.None);
            _logger.LogInformation("Settled enrollment {SubscriptionReference}: never created; claim released.",
                enrollment.SubscriptionReference);
            return null;
        }
        return enrollment;
    }

    private CancellationTokenSource StartBudget(CancellationToken requestAborted)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(_options.RequestBudget);
        return budget;
    }

    private BillingProviderException BudgetExceeded(Exception inner) =>
        new(BillingFailureKind.Unavailable,
            $"The billing provider did not respond within {_options.RequestBudget.TotalSeconds:0} seconds. Try again later.",
            innerException: inner);

    private static string NewSubscriptionReference() => $"eshop-sub-{Guid.NewGuid():N}";

    /// <summary>
    /// The identity store holds no personal names, so the billing customer's first/last name are derived from the
    /// e-mail local part ("jane.doe@x" → "Jane" "Doe"); a single-token local part gets the last name "Shopper".
    /// </summary>
    public static BillingCustomerProfile BuildCustomerProfile(string userKey, string email)
    {
        var localPart = email.Split('@')[0];
        var tokens = localPart.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var first = tokens.Length > 0 ? Capitalize(tokens[0]) : "eShop";
        var last = tokens.Length > 1 ? string.Join(" ", tokens.Skip(1).Select(Capitalize)) : "Shopper";
        return new BillingCustomerProfile(userKey, email, first, last);
    }

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpper(value[0], CultureInfo.InvariantCulture) + value[1..];
}
