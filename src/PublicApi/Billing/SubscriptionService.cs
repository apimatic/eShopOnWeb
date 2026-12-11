using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscribeCommand(string? PlanHandle, string? FirstName, string? LastName);

public enum SubscribeOutcome
{
    /// <summary>This call enrolled the user (or confirmed an enrolment an earlier call could not confirm).</summary>
    Created,

    /// <summary>The user already holds this plan; nothing new was created.</summary>
    AlreadySubscribed,

    /// <summary>The subscription was sent to Maxio but could not be confirmed yet; it is settled on the next read.</summary>
    PendingConfirmation,
}

public record SubscribeResult(SubscribeOutcome Outcome, SubscriptionSnapshot Subscription);

/// <summary>A subscribe whose outcome is still being confirmed with Maxio.</summary>
public record PendingSubscription(string Reference, string PlanHandle, DateTimeOffset RequestedAt);

public record MySubscriptionsResult(IReadOnlyList<SubscriptionSnapshot> Subscriptions, IReadOnlyList<PendingSubscription> Pending);

public interface ISubscriptionService
{
    Task<BillingUser> ResolveUserAsync(ClaimsPrincipal principal);

    Task<PlanCatalog> GetPlansAsync(CancellationToken requestAborted);

    Task<SubscribeResult> SubscribeAsync(BillingUser user, SubscribeCommand command, CancellationToken requestAborted);

    Task<MySubscriptionsResult> GetMySubscriptionsAsync(BillingUser user, CancellationToken requestAborted);
}

/// <summary>
/// Orchestrates the subscribe flow. Every write to Maxio follows one order:
/// <b>claim</b> (a row whose primary key refuses a second caller) → <b>SDK call</b> → <b>record the result</b>.
/// A write whose outcome is unknown is re-read by its reference before this service reports anything.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    /// <summary>Total time one inbound request may spend on Maxio calls (all calls, all retries).</summary>
    internal static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(45);

    /// <summary>Budget for re-reading Maxio after a write whose outcome is unknown; independent of the caller.</summary>
    internal static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(15);

    /// <summary>After this, a <see cref="BillingClaimStatus.Pending"/> claim's holder is presumed gone.</summary>
    internal static readonly TimeSpan PendingLease = TimeSpan.FromMinutes(2);

    internal static readonly TimeSpan PlanCacheTtl = TimeSpan.FromSeconds(60);

    private static readonly string[] EndedStates = { "canceled", "expired", "failed_to_create" };

    private readonly IMaxioBillingGateway _gateway;
    private readonly IBillingClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly MaxioSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(IMaxioBillingGateway gateway, IBillingClaimStore claims, UserManager<ApplicationUser> users,
        IMemoryCache cache, IOptions<MaxioSettings> settings, TimeProvider clock, ILogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _users = users;
        _cache = cache;
        _settings = settings.Value;
        _clock = clock;
        _logger = logger;
    }

    private DateTimeOffset Now => _clock.GetUtcNow();

    public async Task<BillingUser> ResolveUserAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new BillingUserNotFoundException();
        }
        var user = await _users.FindByNameAsync(userName) ?? throw new BillingUserNotFoundException();
        return new BillingUser(user.Id, user.UserName ?? userName, user.Email);
    }

    public Task<PlanCatalog> GetPlansAsync(CancellationToken requestAborted) =>
        BudgetedAsync(ct => GetPlansCachedAsync(forceRefresh: false, ct), requestAborted);

    public Task<SubscribeResult> SubscribeAsync(BillingUser user, SubscribeCommand command, CancellationToken requestAborted) =>
        BudgetedAsync(ct => SubscribeCoreAsync(user, command, ct), requestAborted);

    public Task<MySubscriptionsResult> GetMySubscriptionsAsync(BillingUser user, CancellationToken requestAborted) =>
        BudgetedAsync(ct => GetMySubscriptionsCoreAsync(user, ct), requestAborted);

    // ----- plans -------------------------------------------------------------------------------------------

    private async Task<PlanCatalog> GetPlansCachedAsync(bool forceRefresh, CancellationToken ct)
    {
        var key = "maxio:plans:" + _settings.ProductFamilyHandle;
        if (!forceRefresh && _cache.TryGetValue(key, out PlanCatalog? cached) && cached is not null)
        {
            return cached;
        }
        var catalog = await _gateway.ListPlansAsync(ct);
        _cache.Set(key, catalog, PlanCacheTtl);
        return catalog;
    }

    // ----- subscribe ---------------------------------------------------------------------------------------

    private async Task<SubscribeResult> SubscribeCoreAsync(BillingUser user, SubscribeCommand command, CancellationToken ct)
    {
        var planHandle = command.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle))
        {
            throw new UnknownPlanException("planHandle is required. Choose one from GET /api/subscription-plans.");
        }

        // Cross-operation invariant: the handle must be one the configured family lists.
        var plan = await FindPlanAsync(planHandle, ct);
        await _gateway.EnsureReadyForSubscriptionsAsync(ct);

        var customerId = await EnsureCustomerAsync(user, command, ct);
        return await EnrolAsync(user, plan, customerId, ct);
    }

    private async Task<SubscriptionPlan> FindPlanAsync(string planHandle, CancellationToken ct)
    {
        var catalog = await GetPlansCachedAsync(forceRefresh: false, ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            // The cached list may predate a newly published plan: look once more at the provider before refusing.
            catalog = await GetPlansCachedAsync(forceRefresh: true, ct);
            plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        }
        if (plan is null)
        {
            throw new UnknownPlanException(catalog.IsComplete
                ? $"'{planHandle}' is not an available subscription plan."
                : $"'{planHandle}' was not found in the subscription catalog, which could not be read completely; try again later.");
        }
        return plan;
    }

    /// <summary>Ensures exactly one Maxio customer exists for the user and returns its id.</summary>
    private async Task<int> EnsureCustomerAsync(BillingUser user, SubscribeCommand command, CancellationToken ct)
    {
        var claim = await _claims.GetCustomerClaimAsync(user.UserId, ct);
        if (claim is null)
        {
            claim = new BillingCustomerClaim(user.UserId, Now);
            if (await _claims.TryInsertAsync(claim, ct))
            {
                return await ResolveCustomerAsync(claim, user, command, ct);
            }
            // Refused by the primary key: a concurrent request holds the claim.
            claim = await _claims.GetCustomerClaimAsync(user.UserId, ct)
                ?? throw new BillingOperationInProgressException("Your billing account is being set up; try again in a moment.");
        }

        if (claim.Status == BillingClaimStatus.Completed && claim.ProviderCustomerId is int customerId)
        {
            return customerId;
        }
        if (claim.Status == BillingClaimStatus.Pending && !claim.IsAbandoned(Now, PendingLease))
        {
            throw new BillingOperationInProgressException("Your billing account is being set up; try again in a moment.");
        }

        // Unknown or abandoned: take it over atomically (concurrency stamp), then settle by reference.
        claim.Reclaim(Now);
        if (!await _claims.TryUpdateAsync(claim, ct))
        {
            throw new BillingOperationInProgressException("Your billing account is being set up; try again in a moment.");
        }
        return await ResolveCustomerAsync(claim, user, command, ct);
    }

    /// <summary>Holder of a Pending customer claim: look up by reference first, create only if Maxio has none.</summary>
    private async Task<int> ResolveCustomerAsync(BillingCustomerClaim claim, BillingUser user, SubscribeCommand command, CancellationToken ct)
    {
        try
        {
            var customerId = await _gateway.FindCustomerIdByReferenceAsync(claim.Reference, ct)
                ?? await CreateCustomerSettledAsync(claim, user, command, ct);

            claim.MarkCompleted(customerId, Now);
            await SaveClaimAsync(claim);
            return customerId;
        }
        catch (BillingProviderException ex) when (ex.Kind == BillingFailureKind.Rejected)
        {
            // Maxio refused the customer: nothing was created, so release the claim.
            await _claims.TryRemoveAsync(claim, CancellationToken.None);
            throw;
        }
        catch
        {
            // Anything else: the next caller re-reads Maxio by reference before it creates.
            claim.MarkUnknown(Now);
            await SaveClaimAsync(claim);
            throw;
        }
    }

    private async Task<int> CreateCustomerSettledAsync(BillingCustomerClaim claim, BillingUser user, SubscribeCommand command, CancellationToken ct)
    {
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        var localPart = email.Split('@')[0];
        var customer = new NewBillingCustomer(
            claim.Reference,
            string.IsNullOrWhiteSpace(command.FirstName) ? localPart : command.FirstName.Trim(),
            string.IsNullOrWhiteSpace(command.LastName) ? "Customer" : command.LastName.Trim(),
            email);

        try
        {
            return await _gateway.CreateCustomerAsync(customer, ct);
        }
        catch (BillingProviderException ex) when (ex.Kind == BillingFailureKind.OutcomeUnknown)
        {
            using var reconcile = new CancellationTokenSource(ReconcileBudget);
            try
            {
                if (await _gateway.FindCustomerIdByReferenceAsync(claim.Reference, reconcile.Token) is int found)
                {
                    _logger.LogInformation("Reconciled customer {Reference}: Maxio holds customer {CustomerId}.", claim.Reference, found);
                    return found;
                }
            }
            catch (Exception reread) when (reread is BillingProviderException or OperationCanceledException)
            {
                _logger.LogError(reread, "Re-reading customer {Reference} after an unconfirmed create failed.", claim.Reference);
            }
            _logger.LogError("Customer {Reference} could not be confirmed; claim marked Unknown.", claim.Reference);
            throw;
        }
    }

    /// <summary>Enrols the user in <paramref name="plan"/> at most once per (user, plan).</summary>
    private async Task<SubscribeResult> EnrolAsync(BillingUser user, SubscriptionPlan plan, int customerId, CancellationToken ct)
    {
        var claim = new SubscriptionClaim(user.UserId, plan.Handle, Now);
        if (await _claims.TryInsertAsync(claim, ct))
        {
            return await CreateSubscriptionOwnedAsync(claim, customerId, plan, ct);
        }

        // Refused by the primary key: an earlier or concurrent request holds (user, plan).
        var existing = await _claims.GetSubscriptionClaimAsync(user.UserId, plan.Handle, ct)
            ?? throw new BillingOperationInProgressException("A subscription to this plan is being processed; try again in a moment.");

        switch (existing.Status)
        {
            case BillingClaimStatus.Completed:
            {
                var current = await _gateway.FindSubscriptionByReferenceAsync(existing.Reference, ct);
                if (current?.State is { } state && EndedStates.Contains(state, StringComparer.Ordinal))
                {
                    // The earlier subscription has ended: allow a fresh enrolment under a new reference.
                    existing.RestartForResubscribe(Now);
                    if (!await _claims.TryUpdateAsync(existing, ct))
                    {
                        throw new BillingOperationInProgressException("A subscription to this plan is being processed; try again in a moment.");
                    }
                    return await CreateSubscriptionOwnedAsync(existing, customerId, plan, ct);
                }
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, current ?? Placeholder(existing, plan));
            }

            case BillingClaimStatus.Pending when !existing.IsAbandoned(Now, PendingLease):
                throw new BillingOperationInProgressException("A subscription to this plan is being processed; try again in a moment.");

            default:
            {
                // Unknown or abandoned: take over atomically, then settle by the reference already sent.
                existing.Reclaim(Now);
                if (!await _claims.TryUpdateAsync(existing, ct))
                {
                    throw new BillingOperationInProgressException("A subscription to this plan is being processed; try again in a moment.");
                }

                SubscriptionSnapshot? found;
                try
                {
                    found = await _gateway.FindSubscriptionByReferenceAsync(existing.Reference, ct);
                }
                catch
                {
                    existing.MarkUnknown(Now);
                    await SaveClaimAsync(existing);
                    throw;
                }

                if (found?.ProviderSubscriptionId is int foundId)
                {
                    existing.MarkCompleted(foundId, Now);
                    await SaveClaimAsync(existing);
                    return new SubscribeResult(SubscribeOutcome.Created, found);
                }
                // Maxio has nothing under that reference: the earlier write never landed. Send it again, same reference.
                return await CreateSubscriptionOwnedAsync(existing, customerId, plan, ct);
            }
        }
    }

    /// <summary>Holder of a Pending subscription claim: create, then record; settle an unknown outcome by reference.</summary>
    private async Task<SubscribeResult> CreateSubscriptionOwnedAsync(SubscriptionClaim claim, int customerId, SubscriptionPlan plan, CancellationToken ct)
    {
        try
        {
            var created = await _gateway.CreateSubscriptionAsync(customerId, plan.Handle, claim.Reference, ct);
            claim.MarkCompleted(created.ProviderSubscriptionId!.Value, Now);
            await SaveClaimAsync(claim);
            return new SubscribeResult(SubscribeOutcome.Created, created);
        }
        catch (BillingProviderException ex) when (ex.Kind == BillingFailureKind.OutcomeUnknown)
        {
            var settled = await ReconcileSubscriptionAsync(claim, customerId);
            if (settled?.ProviderSubscriptionId is int settledId)
            {
                claim.MarkCompleted(settledId, Now);
                await SaveClaimAsync(claim);
                return new SubscribeResult(SubscribeOutcome.Created, settled);
            }

            claim.MarkUnknown(Now);
            await SaveClaimAsync(claim);
            _logger.LogError("Subscription {Reference} for plan {PlanHandle} could not be confirmed; claim marked Unknown.", claim.Reference, plan.Handle);
            return new SubscribeResult(SubscribeOutcome.PendingConfirmation, Placeholder(claim, plan));
        }
        catch (BillingProviderException)
        {
            // Rejected (4xx) or refused before sending (credentials/quota): Maxio did not apply it. Release the claim.
            await _claims.TryRemoveAsync(claim, CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// Re-reads Maxio for a subscription whose create could not be confirmed. Runs on its own budget so a caller
    /// who disconnected does not stop the outcome from being recorded.
    /// </summary>
    private async Task<SubscriptionSnapshot?> ReconcileSubscriptionAsync(SubscriptionClaim claim, int customerId)
    {
        using var reconcile = new CancellationTokenSource(ReconcileBudget);
        try
        {
            return await _gateway.FindSubscriptionByReferenceAsync(claim.Reference, reconcile.Token);
        }
        catch (Exception ex) when (ex is BillingProviderException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "FindSubscription for {Reference} failed; falling back to the customer's subscription list.", claim.Reference);
        }

        try
        {
            var all = await _gateway.ListCustomerSubscriptionsAsync(customerId, reconcile.Token);
            return all.FirstOrDefault(s => string.Equals(s.Reference, claim.Reference, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is BillingProviderException or OperationCanceledException)
        {
            _logger.LogError(ex, "Re-reading subscription {Reference} failed.", claim.Reference);
            return null;
        }
    }

    // ----- my subscriptions ----------------------------------------------------------------------------------

    private async Task<MySubscriptionsResult> GetMySubscriptionsCoreAsync(BillingUser user, CancellationToken ct)
    {
        var empty = new MySubscriptionsResult(Array.Empty<SubscriptionSnapshot>(), Array.Empty<PendingSubscription>());

        var customerId = await GetSettledCustomerIdAsync(user, ct);
        var claims = await _claims.ListSubscriptionClaimsAsync(user.UserId, ct);
        if (customerId is null)
        {
            return empty with { Pending = PendingOf(claims) };
        }

        foreach (var claim in claims.Where(c => c.Status == BillingClaimStatus.Unknown || c.IsAbandoned(Now, PendingLease)))
        {
            await SettleSubscriptionClaimAsync(claim, ct);
        }

        var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(customerId.Value, ct);
        var ourReferences = claims.Select(c => c.Reference).ToHashSet(StringComparer.Ordinal);
        var mine = subscriptions
            .Where(s => string.Equals(s.ProductFamilyHandle, _settings.ProductFamilyHandle, StringComparison.Ordinal)
                        || (s.Reference is not null && ourReferences.Contains(s.Reference)))
            .OrderByDescending(s => s.CreatedAt)
            .ToList();

        return new MySubscriptionsResult(mine, PendingOf(claims));
    }

    private async Task<int?> GetSettledCustomerIdAsync(BillingUser user, CancellationToken ct)
    {
        var claim = await _claims.GetCustomerClaimAsync(user.UserId, ct);
        if (claim is null)
        {
            return null;
        }
        if (claim.Status == BillingClaimStatus.Completed)
        {
            return claim.ProviderCustomerId;
        }
        if (claim.Status == BillingClaimStatus.Pending && !claim.IsAbandoned(Now, PendingLease))
        {
            return null; // being set up right now
        }

        claim.Reclaim(Now);
        if (!await _claims.TryUpdateAsync(claim, ct))
        {
            return null;
        }
        try
        {
            if (await _gateway.FindCustomerIdByReferenceAsync(claim.Reference, ct) is int id)
            {
                claim.MarkCompleted(id, Now);
                await SaveClaimAsync(claim);
                return id;
            }
        }
        catch (BillingProviderException ex)
        {
            _logger.LogWarning(ex, "Could not settle customer claim {Reference}.", claim.Reference);
        }
        claim.MarkUnknown(Now);
        await SaveClaimAsync(claim);
        return null;
    }

    private async Task SettleSubscriptionClaimAsync(SubscriptionClaim claim, CancellationToken ct)
    {
        claim.Reclaim(Now);
        if (!await _claims.TryUpdateAsync(claim, ct))
        {
            return; // another request is settling it
        }
        try
        {
            var found = await _gateway.FindSubscriptionByReferenceAsync(claim.Reference, ct);
            if (found?.ProviderSubscriptionId is int id)
            {
                claim.MarkCompleted(id, Now);
                await SaveClaimAsync(claim);
                _logger.LogInformation("Settled subscription claim {Reference}: Maxio subscription {SubscriptionId}.", claim.Reference, id);
                return;
            }
        }
        catch (BillingProviderException ex)
        {
            _logger.LogWarning(ex, "Could not settle subscription claim {Reference}.", claim.Reference);
        }
        // Not found (yet) or unreadable: stays Unknown. A subscribe retry for this plan re-sends under the same reference.
        claim.MarkUnknown(Now);
        await SaveClaimAsync(claim);
    }

    // ----- helpers -----------------------------------------------------------------------------------------

    private static IReadOnlyList<PendingSubscription> PendingOf(IEnumerable<SubscriptionClaim> claims) => claims
        .Where(c => c.Status != BillingClaimStatus.Completed)
        .Select(c => new PendingSubscription(c.Reference, c.PlanHandle, c.ClaimedAt))
        .ToList();

    private static SubscriptionSnapshot Placeholder(SubscriptionClaim claim, SubscriptionPlan plan) => new(
        claim.ProviderSubscriptionId, claim.Reference, plan.Handle, plan.Name, null, plan.PriceInCents, null,
        plan.Interval, plan.IntervalUnit, null, null, null, null);

    /// <summary>
    /// Claim bookkeeping after a Maxio call must not be skipped because the caller went away, so it runs without
    /// the request's token. A concurrency refusal here means the lease expired and another request took over.
    /// </summary>
    private async Task SaveClaimAsync(BillingClaim claim)
    {
        if (!await _claims.TryUpdateAsync(claim, CancellationToken.None))
        {
            _logger.LogWarning("Claim {Reference} was taken over by another request before its result was recorded.", claim.Reference);
        }
    }

    /// <summary>One total time budget per inbound request, linked to the request's own cancellation.</summary>
    private async Task<T> BudgetedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(RequestBudget);
        try
        {
            return await work(budget.Token);
        }
        catch (OperationCanceledException ex) when (!requestAborted.IsCancellationRequested && budget.IsCancellationRequested)
        {
            _logger.LogError("Billing request exceeded its {Budget} budget.", RequestBudget);
            throw new BillingProviderException(BillingFailureKind.Timeout, "The billing provider did not respond in time.", innerException: ex);
        }
    }
}
