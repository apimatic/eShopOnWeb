using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum SubscribeOutcome
{
    /// <summary>A new subscription was created by this request.</summary>
    Created,
    /// <summary>The user already holds a live subscription to this plan (double-submit, retry, or earlier signup).</summary>
    AlreadySubscribed,
    /// <summary>The provider may have created the subscription but it could not be confirmed yet; it is settled on later reads.</summary>
    PendingConfirmation,
}

public sealed record SubscribeResult(SubscribeOutcome Outcome, string PlanHandle, string SubscriptionReference, BillingSubscription? Subscription);

public sealed record PendingEnrollment(string PlanHandle, string SubscriptionReference, string Status, DateTimeOffset RequestedAt);

public sealed record MySubscriptions(IReadOnlyList<BillingSubscription> Subscriptions, IReadOnlyList<PendingEnrollment> PendingEnrollments);

/// <summary>
/// Subscription use cases. Every write to Maxio follows <b>claim → SDK call → record the result</b>:
/// the claim is a row whose primary key the store refuses to insert twice, written before the call,
/// so a double-click or a concurrent retry never reaches Maxio a second time.
/// </summary>
public sealed class SubscriptionService
{
    // Maxio stops processing a request after 120 s (business rule every-request.28).
    private static readonly TimeSpan ProviderProcessingLimit = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan PendingPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxPendingWait = TimeSpan.FromSeconds(10);
    private const int MaxClaimAttempts = 3;

    private readonly CatalogContext _db;
    private readonly IBillingGateway _gateway;
    private readonly IMemoryCache _cache;
    private readonly MaxioSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        CatalogContext db,
        IBillingGateway gateway,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        TimeProvider clock,
        ILogger<SubscriptionService> logger)
    {
        _db = db;
        _gateway = gateway;
        _cache = cache;
        _settings = settings.Value;
        _clock = clock;
        _logger = logger;
    }

    private DateTimeOffset Now => _clock.GetUtcNow();

    /// <summary>A claim not updated for this long belongs to a request that can no longer be running.</summary>
    private TimeSpan StaleAfter =>
        TimeSpan.FromSeconds(_settings.RequestBudgetSeconds + _settings.ReconcileBudgetSeconds) + ProviderProcessingLimit;

    private string CacheKey => "maxio:plans:" + _settings.ProductFamilyHandle;

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken requestAborted)
    {
        using var budget = CreateBudget(requestAborted);
        return await GetCatalogAsync(budget.Token);
    }

    public async Task<SubscribeResult> SubscribeAsync(BillingUser user, string planHandle, CancellationToken requestAborted)
    {
        using var budget = CreateBudget(requestAborted);

        // Cross-operation invariant: only a plan the configured family's list offers can be subscribed to.
        var catalog = await GetCatalogAsync(budget.Token);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new PlanNotOfferedException(planHandle, catalogTruncated: !catalog.IsComplete);
        }

        // Read before any claim or write: a site whose architecture is unknown gets no subscription.
        var collectionMethod = await GetCollectionMethodAsync(budget.Token);

        for (var attempt = 0; attempt < MaxClaimAttempts; attempt++)
        {
            var claim = new SubscriptionEnrollment(user.Reference, plan.Handle, NewSubscriptionReference(), Now);
            if (await TryClaimAsync(claim))
            {
                return await EnrollAsync(claim, user, plan, collectionMethod, budget.Token);
            }

            // The store refused our claim: another request holds (or held) this user+plan.
            var existing = await LoadEnrollmentAsync(user.Reference, plan.Handle);
            if (existing is null)
            {
                continue; // released in between: claim again
            }

            if (existing.Status == SubscriptionEnrollmentStatus.Pending && Now - existing.UpdatedAt < StaleAfter)
            {
                // A concurrent request (e.g. a double-click) is still running: wait for it, then re-evaluate.
                await WaitWhilePendingAsync(user.Reference, plan.Handle, budget.Token);
                existing = await LoadEnrollmentAsync(user.Reference, plan.Handle);
                if (existing is null)
                {
                    continue;
                }

                if (existing.Status == SubscriptionEnrollmentStatus.Pending && Now - existing.UpdatedAt < StaleAfter)
                {
                    throw new SubscriptionInProgressException(
                        "A subscription request for this plan is already being processed. Check your subscriptions shortly.");
                }
            }

            var resolved = await ResolveExistingAsync(existing, budget.Token);
            if (resolved is not null)
            {
                return resolved;
            }
            // null: the old claim was released (its subscription ended or never happened) — claim afresh.
        }

        throw new SubscriptionInProgressException(
            "A subscription request for this plan is already being processed. Check your subscriptions shortly.");
    }

    public async Task<MySubscriptions> GetMySubscriptionsAsync(BillingUser user, CancellationToken requestAborted)
    {
        using var budget = CreateBudget(requestAborted);

        // Settle this user's unconfirmed enrollments first so the answer reflects them.
        var pending = new List<PendingEnrollment>();
        var open = await _db.SubscriptionEnrollments
            .Where(e => e.UserReference == user.Reference && e.Status != SubscriptionEnrollmentStatus.Created)
            .Select(e => new { e.UserReference, e.PlanHandle })
            .ToListAsync(CancellationToken.None);

        foreach (var key in open)
        {
            var claim = await LoadEnrollmentAsync(key.UserReference, key.PlanHandle);
            if (claim is null || claim.Status == SubscriptionEnrollmentStatus.Created)
            {
                continue;
            }

            if (claim.Status == SubscriptionEnrollmentStatus.Pending && Now - claim.UpdatedAt < StaleAfter)
            {
                pending.Add(ToPending(claim)); // still in flight in another request
                continue;
            }

            var (outcome, _) = await SettleClaimAsync(claim);
            if (outcome is SettleOutcome.StillUnknown or SettleOutcome.Busy)
            {
                pending.Add(ToPending(claim));
            }
        }

        var link = await _db.BillingCustomerLinks.AsNoTracking()
            .FirstOrDefaultAsync(l => l.UserReference == user.Reference, CancellationToken.None);
        var customerId = link is { Status: BillingCustomerLinkStatus.Linked, BillingCustomerId: int linkedId }
            ? linkedId
            : await _gateway.FindCustomerIdByReferenceAsync(user.Reference, budget.Token);

        if (customerId is not int id)
        {
            return new MySubscriptions(Array.Empty<BillingSubscription>(), pending);
        }

        var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(id, budget.Token);
        return new MySubscriptions(
            subscriptions.OrderByDescending(s => s.CreatedAt).ToList(),
            pending);
    }

    private async Task<SubscribeResult> EnrollAsync(SubscriptionEnrollment claim, BillingUser user, BillingPlan plan,
        BillingCollectionMethod collectionMethod, CancellationToken ct)
    {
        var keepClaim = false;
        try
        {
            var customerId = await EnsureCustomerAsync(user, ct);
            claim.AttachCustomer(customerId, Now);
            await SaveAsync();

            // Maxio is the system of record: adopt a live subscription to this plan that predates our claim
            // (e.g. created before a restart wiped the in-memory claim store, or by another channel).
            var current = await _gateway.ListCustomerSubscriptionsAsync(customerId, ct);
            var live = current.FirstOrDefault(s => !s.IsTerminal && string.Equals(s.PlanHandle, plan.Handle, StringComparison.Ordinal));
            if (live is not null)
            {
                claim.MarkCreated(live.Id, Now);
                await SaveAsync();
                keepClaim = true;
                _logger.LogInformation(
                    "User {UserReference} already holds Maxio subscription {SubscriptionId} on plan {PlanHandle}",
                    user.Reference, live.Id, plan.Handle);
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, plan.Handle, claim.SubscriptionReference, live);
            }

            BillingSubscription created;
            try
            {
                created = await _gateway.CreateSubscriptionAsync(customerId, plan.Handle, claim.SubscriptionReference, collectionMethod, ct);
            }
            catch (BillingProviderException ex) when (ex.Kind == BillingFailureKind.OutcomeUnknown)
            {
                keepClaim = true;
                return await SettleAfterAmbiguousCreateAsync(claim, user);
            }
            catch (OperationCanceledException)
            {
                // The budget expired or the caller went away after the POST may have been sent.
                keepClaim = true;
                return await SettleAfterAmbiguousCreateAsync(claim, user);
            }

            keepClaim = true;
            claim.MarkCreated(created.Id, Now);
            await SaveAsync();
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} (reference {SubscriptionReference}, state {State}) for user {UserReference} on plan {PlanHandle}, customer {CustomerId}",
                created.Id, claim.SubscriptionReference, created.State, user.Reference, plan.Handle, customerId);
            return new SubscribeResult(SubscribeOutcome.Created, plan.Handle, claim.SubscriptionReference, created);
        }
        finally
        {
            if (!keepClaim)
            {
                // Maxio refused the call (or it was never sent): release the claim so the user can retry.
                await ReleaseAsync(claim);
            }
        }
    }

    private async Task<SubscribeResult> SettleAfterAmbiguousCreateAsync(SubscriptionEnrollment claim, BillingUser user)
    {
        var reconciled = await ReconcileAsync(claim.SubscriptionReference, claim.BillingCustomerId);
        if (reconciled.Subscription is { } found)
        {
            claim.MarkCreated(found.Id, Now);
            await SaveAsync();
            _logger.LogInformation(
                "Ambiguous Maxio create settled: subscription {SubscriptionId} exists for reference {SubscriptionReference}",
                found.Id, claim.SubscriptionReference);
            return new SubscribeResult(SubscribeOutcome.Created, claim.PlanHandle, claim.SubscriptionReference, found);
        }

        claim.MarkUnknown(Now);
        await SaveAsync();
        _logger.LogWarning(
            "Maxio subscription create for user {UserReference}, plan {PlanHandle}, reference {SubscriptionReference} has an unknown outcome; it will be settled on the next read",
            user.Reference, claim.PlanHandle, claim.SubscriptionReference);
        return new SubscribeResult(SubscribeOutcome.PendingConfirmation, claim.PlanHandle, claim.SubscriptionReference, null);
    }

    /// <summary>Returns the result for an existing claim, or null when the claim was released and a new one may be taken.</summary>
    private async Task<SubscribeResult?> ResolveExistingAsync(SubscriptionEnrollment existing, CancellationToken ct)
    {
        if (existing.Status == SubscriptionEnrollmentStatus.Created)
        {
            var current = await FindCurrentAsync(existing, ct);
            if (current is not null && !current.IsTerminal)
            {
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, existing.PlanHandle, existing.SubscriptionReference, current);
            }

            // The recorded subscription has ended (or no longer exists): the user may subscribe again.
            return await ReleaseAsync(existing)
                ? null
                : throw new SubscriptionInProgressException("A subscription request for this plan is already being processed.");
        }

        // Unknown, or an abandoned Pending claim.
        var (outcome, subscription) = await SettleClaimAsync(existing);
        return outcome switch
        {
            SettleOutcome.Confirmed => new SubscribeResult(SubscribeOutcome.AlreadySubscribed, existing.PlanHandle, existing.SubscriptionReference, subscription),
            SettleOutcome.Released => null,
            SettleOutcome.StillUnknown => new SubscribeResult(SubscribeOutcome.PendingConfirmation, existing.PlanHandle, existing.SubscriptionReference, null),
            _ => throw new SubscriptionInProgressException("A subscription request for this plan is already being processed."),
        };
    }

    private async Task<BillingSubscription?> FindCurrentAsync(SubscriptionEnrollment enrollment, CancellationToken ct)
    {
        if (enrollment.BillingCustomerId is int customerId)
        {
            var all = await _gateway.ListCustomerSubscriptionsAsync(customerId, ct);
            return all.FirstOrDefault(s => s.Id == enrollment.BillingSubscriptionId);
        }

        return await _gateway.FindSubscriptionByReferenceAsync(enrollment.SubscriptionReference, ct);
    }

    private enum SettleOutcome { Confirmed, Released, StillUnknown, Busy }

    /// <summary>
    /// Settles an Unknown (or abandoned Pending) claim by re-reading Maxio by the reference sent with the create.
    /// </summary>
    private async Task<(SettleOutcome Outcome, BillingSubscription? Subscription)> SettleClaimAsync(SubscriptionEnrollment claim)
    {
        // Only one request settles a claim at a time (optimistic concurrency on UpdatedAt).
        if (!await TryTakeOverAsync(claim))
        {
            return (SettleOutcome.Busy, null);
        }

        var reconciled = await ReconcileAsync(claim.SubscriptionReference, claim.BillingCustomerId);
        if (reconciled.Subscription is { } found)
        {
            claim.MarkCreated(found.Id, Now);
            await SaveAsync();
            _logger.LogInformation("Settled enrollment {SubscriptionReference}: Maxio subscription {SubscriptionId}", claim.SubscriptionReference, found.Id);
            return (SettleOutcome.Confirmed, found);
        }

        // Confirmed absent and older than anything Maxio could still be processing: the create never landed.
        if (reconciled.ConfirmedAbsent && Now - claim.CreatedAt > StaleAfter)
        {
            _logger.LogInformation("Releasing enrollment {SubscriptionReference}: no Maxio subscription carries it", claim.SubscriptionReference);
            return await ReleaseAsync(claim) ? (SettleOutcome.Released, null) : (SettleOutcome.Busy, null);
        }

        claim.MarkUnknown(Now);
        await SaveAsync();
        return (SettleOutcome.StillUnknown, null);
    }

    private sealed record Reconciliation(BillingSubscription? Subscription, bool ConfirmedAbsent);

    /// <summary>Re-reads Maxio by subscription reference, on a budget of its own (the request's may be spent).</summary>
    private async Task<Reconciliation> ReconcileAsync(string subscriptionReference, int? customerId)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_settings.ReconcileBudgetSeconds));
        try
        {
            var found = await _gateway.FindSubscriptionByReferenceAsync(subscriptionReference, cts.Token);
            if (found is not null)
            {
                return new Reconciliation(found, false);
            }

            if (customerId is int id)
            {
                var all = await _gateway.ListCustomerSubscriptionsAsync(id, cts.Token);
                found = all.FirstOrDefault(s => string.Equals(s.Reference, subscriptionReference, StringComparison.Ordinal));
            }

            return new Reconciliation(found, found is null);
        }
        catch (Exception ex) when (ex is BillingProviderException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not re-read Maxio for subscription reference {SubscriptionReference}", subscriptionReference);
            return new Reconciliation(null, false);
        }
    }

    private async Task<int> EnsureCustomerAsync(BillingUser user, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxClaimAttempts; attempt++)
        {
            var link = new BillingCustomerLink(user.Reference, Now);
            if (await TryClaimAsync(link))
            {
                return await ProvisionCustomerAsync(link, user, ct);
            }

            var existing = await LoadLinkAsync(user.Reference);
            if (existing is null)
            {
                continue;
            }

            if (existing is { Status: BillingCustomerLinkStatus.Linked, BillingCustomerId: int id })
            {
                return id;
            }

            if (Now - existing.UpdatedAt < StaleAfter)
            {
                // Another request is provisioning this user's customer: wait for it, then re-check.
                await WaitAsync(async () => (await LoadLinkAsync(user.Reference))?.Status == BillingCustomerLinkStatus.Pending, ct);
                continue;
            }

            // Abandoned claim: take it over (only one request wins) and provision.
            existing.Touch(Now);
            if (await TrySaveWithConcurrencyAsync(existing))
            {
                return await ProvisionCustomerAsync(existing, user, ct);
            }
        }

        throw new SubscriptionInProgressException("Your billing account is being set up. Try again shortly.");
    }

    private async Task<int> ProvisionCustomerAsync(BillingCustomerLink link, BillingUser user, CancellationToken ct)
    {
        var linked = false;
        try
        {
            // Maxio keeps one customer per reference: look it up first and reuse it (rule createCustomer.1).
            var customerId = await _gateway.FindCustomerIdByReferenceAsync(user.Reference, ct);
            if (customerId is null)
            {
                var (firstName, lastName) = DeriveNames(user.Email);
                try
                {
                    customerId = await _gateway.CreateCustomerAsync(user, firstName, lastName, ct);
                    _logger.LogInformation("Created Maxio customer {CustomerId} for user {UserReference}", customerId, user.Reference);
                }
                catch (BillingProviderException ex) when (ex.Kind is BillingFailureKind.Rejected or BillingFailureKind.OutcomeUnknown)
                {
                    // Our create may have landed, or the reference was taken concurrently: re-read by reference.
                    customerId = await RereadCustomerAsync(user.Reference);
                    if (customerId is null)
                    {
                        throw;
                    }
                }
                catch (OperationCanceledException)
                {
                    customerId = await RereadCustomerAsync(user.Reference);
                    if (customerId is null)
                    {
                        throw;
                    }
                }
            }

            link.MarkLinked(customerId.Value, Now);
            await SaveAsync();
            linked = true;
            return customerId.Value;
        }
        finally
        {
            if (!linked)
            {
                // Safe to release: the reference uniqueness at Maxio stops a later attempt creating a second customer.
                await ReleaseAsync(link);
            }
        }
    }

    private async Task<int?> RereadCustomerAsync(string reference)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_settings.ReconcileBudgetSeconds));
        try
        {
            return await _gateway.FindCustomerIdByReferenceAsync(reference, cts.Token);
        }
        catch (Exception ex) when (ex is BillingProviderException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not re-read Maxio customer for reference {UserReference}", reference);
            return null;
        }
    }

    private async Task<PlanCatalog> GetCatalogAsync(CancellationToken ct)
    {
        if (_settings.PlanCacheSeconds > 0 && _cache.TryGetValue(CacheKey, out PlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var catalog = await _gateway.ListPlansAsync(ct);
        if (_settings.PlanCacheSeconds > 0)
        {
            _cache.Set(CacheKey, catalog, TimeSpan.FromSeconds(_settings.PlanCacheSeconds));
        }

        return catalog;
    }

    /// <summary>The site's invoicing architecture changes rarely: read it once and cache it for an hour.</summary>
    private async Task<BillingCollectionMethod> GetCollectionMethodAsync(CancellationToken ct)
    {
        var key = "maxio:collection-method";
        if (_cache.TryGetValue(key, out BillingCollectionMethod cached))
        {
            return cached;
        }

        var method = await _gateway.GetInvoiceCollectionMethodAsync(ct);
        _cache.Set(key, method, TimeSpan.FromHours(1));
        return method;
    }

    private CancellationTokenSource CreateBudget(CancellationToken requestAborted)
    {
        // The one total bound for every Maxio call made while serving this request.
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.RequestBudgetSeconds));
        return cts;
    }

    private Task WaitWhilePendingAsync(string userReference, string planHandle, CancellationToken ct) =>
        WaitAsync(async () => (await LoadEnrollmentAsync(userReference, planHandle))?.Status == SubscriptionEnrollmentStatus.Pending, ct);

    private async Task WaitAsync(Func<Task<bool>> stillPending, CancellationToken ct)
    {
        var deadline = Now + MaxPendingWait;
        while (Now < deadline && await stillPending())
        {
            await Task.Delay(PendingPollInterval, ct);
        }
    }

    /// <summary>
    /// Inserts a claim row. Returns false when the store refuses it because the key exists:
    /// SQL Server raises <see cref="DbUpdateException"/>; the EF in-memory provider raises <see cref="ArgumentException"/>.
    /// </summary>
    private async Task<bool> TryClaimAsync(object claim)
    {
        _db.Add(claim);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException || (ex is DbUpdateException && ex is not DbUpdateConcurrencyException))
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task<bool> TryTakeOverAsync(SubscriptionEnrollment claim)
    {
        claim.Touch(Now);
        return await TrySaveWithConcurrencyAsync(claim);
    }

    private async Task<bool> TrySaveWithConcurrencyAsync(object entity)
    {
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(entity).State = EntityState.Detached;
            return false;
        }
    }

    private async Task<bool> ReleaseAsync(object claim)
    {
        try
        {
            _db.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Someone else changed or removed it first.
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch (Exception ex)
        {
            _db.Entry(claim).State = EntityState.Detached;
            _logger.LogError(ex, "Failed to release billing claim {ClaimType}", claim.GetType().Name);
            return false;
        }
    }

    // Claim bookkeeping is never abandoned half-way because the caller disconnected.
    private Task SaveAsync() => _db.SaveChangesAsync(CancellationToken.None);

    private async Task<SubscriptionEnrollment?> LoadEnrollmentAsync(string userReference, string planHandle)
    {
        DetachTracked<SubscriptionEnrollment>(e => e.UserReference == userReference && e.PlanHandle == planHandle);
        return await _db.SubscriptionEnrollments
            .FirstOrDefaultAsync(e => e.UserReference == userReference && e.PlanHandle == planHandle, CancellationToken.None);
    }

    private async Task<BillingCustomerLink?> LoadLinkAsync(string userReference)
    {
        DetachTracked<BillingCustomerLink>(l => l.UserReference == userReference);
        return await _db.BillingCustomerLinks
            .FirstOrDefaultAsync(l => l.UserReference == userReference, CancellationToken.None);
    }

    /// <summary>Drops a cached tracked instance so the next query reads what the store holds now.</summary>
    private void DetachTracked<T>(Func<T, bool> match) where T : class
    {
        foreach (var entry in _db.ChangeTracker.Entries<T>().Where(e => match(e.Entity)).ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    private static PendingEnrollment ToPending(SubscriptionEnrollment e) =>
        new(e.PlanHandle, e.SubscriptionReference, e.Status == SubscriptionEnrollmentStatus.Pending ? "processing" : "awaiting_confirmation", e.CreatedAt);

    private static string NewSubscriptionReference() => "eshop-" + Guid.NewGuid().ToString("N");

    /// <summary>eShop users have no name fields; derive a display name from the e-mail local part.</summary>
    internal static (string FirstName, string LastName) DeriveNames(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => s.Length == 0 ? s : char.ToUpper(s[0], CultureInfo.InvariantCulture) + s[1..];

        return parts.Length switch
        {
            0 => ("eShop", "Customer"),
            1 => (Cap(parts[0]), "Customer"),
            _ => (Cap(parts[0]), Cap(parts[^1])),
        };
    }
}
