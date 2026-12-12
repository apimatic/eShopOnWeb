using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The shopper a billing call is made for, taken from the authenticated token.</summary>
public record Shopper(string UserReference, string Email, string? FirstName = null, string? LastName = null);

public record SubscribeResult(BillingSubscription Subscription, BillingPlan? Plan, bool Created);

public record MySubscriptionsResult(IReadOnlyList<BillingSubscription> Subscriptions, IReadOnlyList<string> PlansAwaitingConfirmation);

/// <summary>
/// Orchestrates the subscribe flow: validate the plan → claim locally → ensure the Maxio customer →
/// guard against an existing live subscription → create → record. Every outbound call shares one
/// time budget per request; an ambiguous create is settled by looking it up by its reference.
/// </summary>
public class SubscriptionService
{
    /// <summary>Total budget for the Maxio calls of one API request (the per-attempt SDK timeout is 10 s).</summary>
    internal static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);

    /// <summary>Separate budget for settling an ambiguous create, so it still runs after the main budget is spent.</summary>
    internal static readonly TimeSpan SettlementBudget = TimeSpan.FromSeconds(10);

    /// <summary>A pending claim older than this can no longer belong to a running request.</summary>
    internal static readonly TimeSpan StaleClaimAfter = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan PlanCacheDuration = TimeSpan.FromSeconds(30);
    private const string PlanCacheKey = "maxio:plan-catalog";
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromHours(1);
    private const string SiteCacheKey = "maxio:site-architecture";

    private readonly MaxioBillingGateway _gateway;
    private readonly ISubscriptionEnrollmentStore _store;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _clock;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioBillingGateway gateway, ISubscriptionEnrollmentStore store, IMemoryCache cache,
        TimeProvider clock, ILogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _store = store;
        _cache = cache;
        _clock = clock;
        _logger = logger;
    }

    // ------------------------------------------------------------------ GET /api/subscription-plans

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken requestAborted)
    {
        using var budget = Budget(requestAborted);
        return await GetPlanCatalogAsync(budget.Token);
    }

    // ------------------------------------------------------------------ POST /api/subscriptions

    public async Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken requestAborted)
    {
        // The user reference is the sign-in email (PII), so it is not put in the log scope.
        using var scope = _logger.BeginScope(new Dictionary<string, object> { ["PlanHandle"] = planHandle });

        // Not linked to requestAborted: once a create is on the wire, a client disconnect must not
        // turn it into an unknown outcome. The budget still bounds the whole request.
        using var budget = new CancellationTokenSource(RequestBudget);
        var ct = budget.Token;

        // Cross-operation invariant: the handle must be one this application offers.
        var catalog = await GetPlanCatalogAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (catalog.Truncated)
            {
                throw new BillingException(BillingFailureKind.Unavailable,
                    "The plan catalog could not be read completely; try again later.");
            }
            throw new BillingException(BillingFailureKind.Rejected, $"'{planHandle}' is not an available subscription plan.",
                HttpStatusCode.BadRequest);
        }
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingFailureKind.Rejected,
                $"Plan '{planHandle}' requires a payment method, which this storefront does not collect yet.", HttpStatusCode.BadRequest);
        }

        // At most three rounds: a stale or ended claim is cleared and the claim retried.
        for (var round = 0; round < 3; round++)
        {
            var claim = await _store.TryClaimEnrollmentAsync(shopper.UserReference, plan.Handle, ct);
            if (claim is not null)
            {
                return await EnrollAsync(claim, shopper, plan, ct);
            }

            var resolved = await ResolveExistingClaimAsync(shopper.UserReference, plan, ct);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        throw new DuplicateException("A subscription request for this plan is already being processed.");
    }

    /// <summary>
    /// Another request holds (or held) the claim for this shopper and plan. Returns the existing
    /// subscription, throws 409 while the other request is still running, or returns <c>null</c>
    /// after clearing a claim that no longer stands for a live subscription.
    /// </summary>
    private async Task<SubscribeResult?> ResolveExistingClaimAsync(string userReference, BillingPlan plan, CancellationToken ct)
    {
        var existing = await _store.GetEnrollmentAsync(userReference, plan.Handle, ct);
        if (existing is null)
        {
            return null; // released in the meantime — claim again
        }

        var now = _clock.GetUtcNow();
        switch (existing.Status)
        {
            case EnrollmentStatus.Active:
                var current = await _gateway.ReadSubscriptionAsync(existing.ExternalSubscriptionId!.Value, ct);
                if (current is { IsLive: true })
                {
                    _logger.LogInformation("Duplicate subscribe for an active enrollment; returning subscription {SubscriptionId}.", current.Id);
                    return new SubscribeResult(current, plan, Created: false);
                }
                // Canceled/expired at Maxio since: the shopper may subscribe again.
                await _store.TryReleaseEnrollmentAsync(existing, CancellationToken.None);
                return null;

            case EnrollmentStatus.Unknown:
            case EnrollmentStatus.Pending when existing.IsStalePending(now, StaleClaimAfter):
                var settled = await SettleAsync(existing);
                return settled is null ? null : new SubscribeResult(settled, plan, Created: true);

            default:
                throw new DuplicateException("A subscription request for this plan is already being processed.");
        }
    }

    private async Task<SubscribeResult> EnrollAsync(SubscriptionEnrollment claim, Shopper shopper, BillingPlan plan, CancellationToken ct)
    {
        int customerId;
        SiteBillingArchitecture architecture;
        try
        {
            architecture = await GetSiteArchitectureAsync(ct);
            customerId = await EnsureCustomerAsync(shopper, ct);
            claim.AttachCustomer(customerId, _clock.GetUtcNow());
            await _store.TrySaveEnrollmentAsync(claim, ct);

            // Claims are lost when the in-memory database restarts, but Maxio keeps the subscription:
            // adopt a live one on the same plan instead of creating a second.
            var live = (await _gateway.ListCustomerSubscriptionsAsync(customerId, ct))
                .FirstOrDefault(s => s.IsLive && string.Equals(s.ProductHandle, plan.Handle, StringComparison.Ordinal));
            if (live is not null)
            {
                claim.MarkActive(live.Id, _clock.GetUtcNow());
                await _store.TrySaveEnrollmentAsync(claim, CancellationToken.None);
                _logger.LogInformation("Adopted existing live subscription {SubscriptionId} for customer {CustomerId}.", live.Id, customerId);
                return new SubscribeResult(live, plan, Created: false);
            }
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException or DuplicateException)
        {
            // Nothing was written at Maxio for this enrollment yet: release the claim so a retry can proceed.
            await _store.TryReleaseEnrollmentAsync(claim, CancellationToken.None);
            if (ex is OperationCanceledException)
            {
                throw new BillingException(BillingFailureKind.Unavailable, "The billing provider did not answer within the time budget.", innerException: ex);
            }
            throw;
        }

        BillingSubscription created;
        try
        {
            created = await _gateway.CreateSubscriptionAsync(customerId, plan.Handle, claim.SubscriptionReference, architecture, ct);
        }
        catch (BillingException ex) when (ex.Kind == BillingFailureKind.OutcomeUnknown)
        {
            // The create may have landed: settle it here, before answering.
            var settled = await SettleAsync(claim);
            if (settled is not null)
            {
                return new SubscribeResult(settled, plan, Created: true);
            }
            throw new BillingException(BillingFailureKind.Unavailable,
                "The billing provider did not create the subscription. It is safe to try again.", innerException: ex);
        }
        catch (BillingException)
        {
            // A definite refusal (e.g. 422): nothing was created.
            await _store.TryReleaseEnrollmentAsync(claim, CancellationToken.None);
            throw;
        }

        claim.MarkActive(created.Id, _clock.GetUtcNow());
        if (!await _store.TrySaveEnrollmentAsync(claim, CancellationToken.None))
        {
            _logger.LogWarning("Enrollment claim changed while subscription {SubscriptionId} was being created.", created.Id);
        }
        _logger.LogInformation("Created subscription {SubscriptionId} ({State}) for customer {CustomerId}.", created.Id, created.State, customerId);
        return new SubscribeResult(created, plan, Created: true);
    }

    /// <summary>
    /// Settles an enrollment whose create may or may not have landed, by looking the subscription up
    /// by the reference the create carried. Returns it when found (claim → Active); returns
    /// <c>null</c> when Maxio has no such subscription (claim released). When the lookup itself
    /// fails, the claim is marked <see cref="EnrollmentStatus.Unknown"/> — to be settled by the next
    /// subscribe or my-subscriptions call — and a 503 is thrown.
    /// </summary>
    private async Task<BillingSubscription?> SettleAsync(SubscriptionEnrollment claim)
    {
        using var settlement = new CancellationTokenSource(SettlementBudget);
        BillingSubscription? found;
        try
        {
            found = await _gateway.FindSubscriptionByReferenceAsync(claim.SubscriptionReference, settlement.Token);
        }
        catch (BillingException ex)
        {
            claim.MarkUnknown(_clock.GetUtcNow());
            await _store.TrySaveEnrollmentAsync(claim, CancellationToken.None);
            _logger.LogError(ex, "Could not settle enrollment {SubscriptionReference}; left as Unknown.", claim.SubscriptionReference);
            throw new BillingException(BillingFailureKind.OutcomeUnknown,
                "The subscription could not be confirmed yet. It will be reconciled automatically; check your subscriptions shortly.",
                innerException: ex);
        }

        if (found is not null && (claim.ExternalCustomerId is null || found.CustomerId == claim.ExternalCustomerId))
        {
            claim.MarkActive(found.Id, _clock.GetUtcNow());
            await _store.TrySaveEnrollmentAsync(claim, CancellationToken.None);
            _logger.LogWarning("Settled enrollment {SubscriptionReference}: subscription {SubscriptionId} exists.", claim.SubscriptionReference, found.Id);
            return found;
        }

        await _store.TryReleaseEnrollmentAsync(claim, CancellationToken.None);
        _logger.LogWarning("Settled enrollment {SubscriptionReference}: no subscription was created; claim released.", claim.SubscriptionReference);
        return null;
    }

    /// <summary>
    /// Returns the Maxio customer id for the shopper, creating the customer once. The local link row is
    /// the claim; Maxio's one-customer-per-reference rule backs it up across restarts.
    /// </summary>
    private async Task<int> EnsureCustomerAsync(Shopper shopper, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var link = await _store.GetCustomerLinkAsync(shopper.UserReference, ct);
        if (link is { IsComplete: true })
        {
            return link.ExternalCustomerId!.Value;
        }

        if (link is null)
        {
            link = await _store.TryClaimCustomerLinkAsync(shopper.UserReference, ct);
            if (link is null)
            {
                link = await _store.GetCustomerLinkAsync(shopper.UserReference, ct);
                if (link is { IsComplete: true })
                {
                    return link.ExternalCustomerId!.Value;
                }
                if (link is not null && !link.IsStale(now, StaleClaimAfter))
                {
                    throw new DuplicateException("Your billing account is being set up by another request; try again in a moment.");
                }
            }
        }
        else if (!link.IsStale(now, StaleClaimAfter))
        {
            throw new DuplicateException("Your billing account is being set up by another request; try again in a moment.");
        }
        // Here we hold the link claim, or took over a stale one (or it vanished): Maxio's reference
        // uniqueness still prevents a second customer.

        try
        {
            var customerId = await _gateway.FindCustomerIdByReferenceAsync(shopper.UserReference, ct)
                ?? await CreateCustomerAsync(shopper, ct);

            if (link is not null)
            {
                link.Complete(customerId, _clock.GetUtcNow());
                await _store.TrySaveCustomerLinkAsync(link, CancellationToken.None);
            }
            return customerId;
        }
        catch (Exception) when (link is not null && !link.IsComplete)
        {
            await _store.TryReleaseCustomerLinkAsync(link, CancellationToken.None);
            throw;
        }
    }

    private async Task<int> CreateCustomerAsync(Shopper shopper, CancellationToken ct)
    {
        var (first, last) = CustomerName(shopper);
        try
        {
            var id = await _gateway.CreateCustomerAsync(shopper.UserReference, shopper.Email, first, last, ct);
            _logger.LogInformation("Created Maxio customer {CustomerId}.", id);
            return id;
        }
        catch (BillingException ex) when (ex.Kind is BillingFailureKind.OutcomeUnknown
                                          || (ex.Kind is BillingFailureKind.Rejected && ex.ProviderStatus == HttpStatusCode.UnprocessableEntity))
        {
            // Unknown outcome, or a 422 that may mean "this reference is already taken" (a concurrent
            // create): settle by reading the customer back by the reference we sent.
            using var settlement = new CancellationTokenSource(SettlementBudget);
            int? existing;
            try
            {
                existing = await _gateway.FindCustomerIdByReferenceAsync(shopper.UserReference, settlement.Token);
            }
            catch (BillingException lookupFailure)
            {
                throw new BillingException(BillingFailureKind.Unavailable,
                    "Your billing account could not be confirmed. It is safe to try again.", innerException: lookupFailure);
            }

            if (existing is not null)
            {
                _logger.LogInformation("Adopted Maxio customer {CustomerId} after an inconclusive create.", existing);
                return existing.Value;
            }
            if (ex.Kind is BillingFailureKind.OutcomeUnknown)
            {
                throw new BillingException(BillingFailureKind.Unavailable,
                    "Your billing account could not be created. It is safe to try again.", innerException: ex);
            }
            throw; // a genuine validation refusal
        }
    }

    private static (string First, string Last) CustomerName(Shopper shopper)
    {
        var first = shopper.FirstName?.Trim();
        var last = shopper.LastName?.Trim();
        if (string.IsNullOrEmpty(first))
        {
            var at = shopper.Email.IndexOf('@');
            first = at > 0 ? shopper.Email[..at] : shopper.UserReference;
        }
        if (string.IsNullOrEmpty(last))
        {
            last = "eShopOnWeb customer";
        }
        return (first, last);
    }

    // ------------------------------------------------------------------ GET /api/my-subscriptions

    public async Task<MySubscriptionsResult> GetMySubscriptionsAsync(string userReference, CancellationToken requestAborted)
    {
        using var budget = Budget(requestAborted);
        var ct = budget.Token;
        var now = _clock.GetUtcNow();

        // Settle enrollments whose outcome is still open before reporting.
        var awaiting = new List<string>();
        foreach (var enrollment in await _store.ListEnrollmentsAsync(userReference, ct))
        {
            if (enrollment.Status is EnrollmentStatus.Unknown || enrollment.IsStalePending(now, StaleClaimAfter))
            {
                try
                {
                    await SettleAsync(enrollment);
                }
                catch (BillingException)
                {
                    awaiting.Add(enrollment.PlanHandle);
                }
            }
        }

        var link = await _store.GetCustomerLinkAsync(userReference, ct);
        var customerId = link?.ExternalCustomerId ?? await _gateway.FindCustomerIdByReferenceAsync(userReference, ct);
        if (customerId is null)
        {
            return new MySubscriptionsResult(Array.Empty<BillingSubscription>(), awaiting);
        }

        var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(customerId.Value, ct);
        return new MySubscriptionsResult(
            subscriptions.OrderByDescending(s => s.CreatedAt).ToList(),
            awaiting);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<PlanCatalog> GetPlanCatalogAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(PlanCacheKey, out PlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var catalog = await _gateway.ListPlansAsync(ct);
        _cache.Set(PlanCacheKey, catalog, PlanCacheDuration);
        return catalog;
    }

    private async Task<SiteBillingArchitecture> GetSiteArchitectureAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(SiteCacheKey, out SiteBillingArchitecture cached))
        {
            return cached;
        }

        var architecture = await _gateway.ReadSiteArchitectureAsync(ct);
        _cache.Set(SiteCacheKey, architecture, SiteCacheDuration);
        return architecture;
    }

    private static CancellationTokenSource Budget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(RequestBudget);
        return cts;
    }
}
