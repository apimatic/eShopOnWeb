using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Owns the subscribe workflow: validate the plan against the provider's legal
/// set, take an application claim, ensure a customer, create the subscription
/// and settle ambiguous outcomes before reporting anything to the caller.
/// </summary>
public sealed class SubscriptionOrchestrator
{
    private readonly CatalogContext _db;
    private readonly MaxioBillingService _maxio;
    private readonly ILogger<SubscriptionOrchestrator> _logger;

    public SubscriptionOrchestrator(
        CatalogContext db,
        MaxioBillingService maxio,
        ILogger<SubscriptionOrchestrator> logger)
    {
        _db = db;
        _maxio = maxio;
        _logger = logger;
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        string userKey,
        string email,
        string? requestedPlanHandle,
        CancellationToken cancellationToken)
    {
        // The legal set is defined by the configured family, never by the body.
        var plans = await _maxio.ListPlansAsync(cancellationToken);
        var plan = string.IsNullOrWhiteSpace(requestedPlanHandle)
            ? plans.Plans.FirstOrDefault()
            : plans.Plans.FirstOrDefault(candidate =>
                string.Equals(candidate.Handle, requestedPlanHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is null || string.IsNullOrWhiteSpace(plan.Handle))
        {
            throw new SubscriptionRequestException(
                "The requested plan is not offered by the configured subscription catalog.");
        }

        // Fast path for a repeated request. The primary-key insert below is
        // still the concurrency guard: a read alone would let two callers
        // through and must not be mistaken for a refusal.
        var existingClaim = await _db.SubscriptionClaims
            .SingleOrDefaultAsync(item => item.UserId == userKey, cancellationToken);
        if (existingClaim is not null)
        {
            return await ResumeAsync(existingClaim, email, plan, cancellationToken);
        }

        var claim = new SubscriptionClaim(
            userKey,
            MaxioReferences.ForCustomer(userKey),
            MaxioReferences.ForSubscription(userKey));

        _db.SubscriptionClaims.Add(claim);

        try
        {
            // Claim first: the primary key refuses a second concurrent caller
            // before either caller can reach the provider.
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another caller won the claim. Drop every tracked instance from
            // this request before loading the winner, so the winner can be
            // updated without a duplicate-tracking conflict.
            foreach (var entry in _db.ChangeTracker.Entries<SubscriptionClaim>().ToList())
            {
                entry.State = EntityState.Detached;
            }

            var winner = await _db.SubscriptionClaims
                .SingleAsync(item => item.UserId == userKey, cancellationToken);
            return await ResumeAsync(winner, email, plan, cancellationToken);
        }

        try
        {
            var customerId = await EnsureCustomerAsync(claim, email, cancellationToken);
            var confirmation = await _maxio.CreateSubscriptionAsync(
                customerId,
                plan.Handle,
                claim.SubscriptionReference,
                NextBillingDateFor(plan),
                cancellationToken);

            claim.RecordSubscription(confirmation.Id, plan.Handle);
            await _db.SaveChangesAsync(cancellationToken);
            return confirmation;
        }
        catch (MaxioProviderException ex) when (ex.IsAmbiguousWrite)
        {
            // Keep the claim: a later request must reconcile, never re-create.
            claim.MarkUnknown(ex.Message);
            await SaveWithoutCancellationAsync();
            throw;
        }
        catch (Exception)
        {
            await ReleaseClaimAsync(claim);
            throw;
        }
    }

    private async Task<int> EnsureCustomerAsync(
        SubscriptionClaim claim,
        string email,
        CancellationToken cancellationToken)
    {
        if (claim.MaxioCustomerId is { } knownId)
        {
            return knownId;
        }

        var customerId = await _maxio.EnsureCustomerAsync(
            claim.CustomerReference,
            email,
            cancellationToken);
        claim.RecordCustomer(customerId);
        await _db.SaveChangesAsync(cancellationToken);
        return customerId;
    }

    private async Task<SubscriptionDto> ResumeAsync(
        SubscriptionClaim existing,
        string email,
        SubscriptionPlanDto plan,
        CancellationToken cancellationToken)
    {
        var planHandle = plan.Handle;
        if (existing.Status == SubscriptionClaimStatus.Completed && existing.MaxioSubscriptionId is { } knownId)
        {
            var fresh = await _maxio.ReadSubscriptionAsync(knownId, cancellationToken);
            if (fresh is not null)
            {
                EnsureSamePlan(fresh, planHandle);
                return fresh;
            }
        }

        var found = await _maxio.FindSubscriptionAsync(existing.SubscriptionReference, cancellationToken);
        if (found is not null)
        {
            EnsureSamePlan(found, planHandle);
            existing.RecordSubscription(found.Id, found.PlanHandle);
            await _db.SaveChangesAsync(cancellationToken);
            return found;
        }

        if (existing.Status == SubscriptionClaimStatus.Unknown)
        {
            throw new SubscriptionConflictException(
                "A previous subscription request has an unknown outcome. Retry to reconcile it.");
        }

        if (existing.Status == SubscriptionClaimStatus.Pending)
        {
            // Another caller owns this claim and may be between its claim save
            // and the provider write. Wait for that subscription to appear
            // rather than sending a second create that races the first one.
            for (var attempt = 0; attempt < 5; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
                var raced = await _maxio.FindSubscriptionAsync(existing.SubscriptionReference, cancellationToken);
                if (raced is null)
                {
                    continue;
                }

                EnsureSamePlan(raced, planHandle);
                existing.RecordSubscription(raced.Id, raced.PlanHandle);
                await _db.SaveChangesAsync(cancellationToken);
                return raced;
            }

            if (DateTimeOffset.UtcNow - existing.UpdatedAtUtc < TimeSpan.FromMinutes(2))
            {
                throw new SubscriptionConflictException(
                    "A subscription request for this account is already in progress. Retry shortly.");
            }
        }

        // Stale pending claim with no provider-side subscription: it is safe
        // to continue using the claim that an earlier caller abandoned.
        var customerId = await EnsureCustomerAsync(existing, email, cancellationToken);
        var confirmation = await _maxio.CreateSubscriptionAsync(
            customerId,
            planHandle,
            existing.SubscriptionReference,
            NextBillingDateFor(plan),
            cancellationToken);

        existing.RecordSubscription(confirmation.Id, planHandle);
        await _db.SaveChangesAsync(cancellationToken);
        return confirmation;
    }

    /// <summary>
    /// The SDK documents that a future next_billing_at creates a subscription
    /// without an initial charge or captured payment. One plan interval from
    /// now is the first scheduled charge, derived from the provider's own
    /// interval/interval_unit rather than a hard-coded catalog value.
    /// </summary>
    private static DateTimeOffset NextBillingDateFor(SubscriptionPlanDto plan)
    {
        var interval = Math.Max(1, plan.Interval);
        var isDaily = string.Equals(
            plan.IntervalUnit,
            IntervalUnit.Day.Value,
            StringComparison.OrdinalIgnoreCase);

        return isDaily
            ? DateTimeOffset.UtcNow.AddDays(interval)
            : DateTimeOffset.UtcNow.AddMonths(interval);
    }

    private static void EnsureSamePlan(SubscriptionDto subscription, string planHandle)
    {
        if (!string.IsNullOrWhiteSpace(subscription.PlanHandle) &&
            !string.Equals(subscription.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase))
        {
            throw new SubscriptionConflictException(
                $"This account is already subscribed to plan '{subscription.PlanHandle}'.");
        }
    }

    private async Task ReleaseClaimAsync(SubscriptionClaim claim)
    {
        _db.SubscriptionClaims.Remove(claim);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release a subscription claim for {UserKey}", claim.UserId);
        }
    }

    private async Task SaveWithoutCancellationAsync()
    {
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not persist the unknown-outcome claim state");
        }
    }
}
