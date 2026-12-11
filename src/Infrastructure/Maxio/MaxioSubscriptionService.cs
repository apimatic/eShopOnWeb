using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Subscribe flow against Maxio Advanced Billing (system of record). For every write the order is:
/// claim row in our own store (primary key refuses a duplicate) -> Maxio call -> record the result.
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(15);
    /// <summary>A claim still "Claiming" after this long belongs to a dead request and is settled like an unknown outcome.</summary>
    private static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, CatalogContext db,
        IOptions<MaxioOptions> options, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _options = options.Value;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Budget(ct, ReadBudget);
        return await ListPlansCoreAsync(cts.Token);
    }

    private async Task<SubscriptionPlanList> ListPlansCoreAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var complete = false;
        try
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct);

                foreach (var p in items.Select(i => i.Product))
                {
                    if (p is null || p.ArchivedAt is not null || string.IsNullOrWhiteSpace(p.Handle)) continue;
                    plans.Add(new SubscriptionPlan(
                        p.Handle, p.Name ?? p.Handle, p.PriceInCents ?? 0, p.Interval, p.IntervalUnit?.Value,
                        Subscribable: p.RequireCreditCard != true));
                }

                if (items.Count < PageSize) { complete = true; break; }
            }
        }
        catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogError("Maxio product family '{Family}' was not found (HTTP 404); check Maxio:ProductFamilyHandle.", _options.ProductFamilyHandle);
            throw new SubscriptionServiceException(SubscriptionFailure.Unavailable, "The subscription catalog is not available.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Listing Maxio plans failed ({Type}).", ex.GetType().Name);
            throw new SubscriptionServiceException(SubscriptionFailure.Unavailable, "The subscription catalog is temporarily unavailable.", ex);
        }

        _logger.LogInformation("Listed {Count} Maxio plans (complete: {Complete}).", plans.Count, complete);
        return new SubscriptionPlanList(plans, complete);
    }

    // -------------------------------------------------------------- subscribe

    public async Task<SubscribeResult> SubscribeAsync(string userId, string email, string userName, string planHandle, CancellationToken ct)
    {
        using var cts = Budget(ct, SubscribeBudget);
        ct = cts.Token;

        // Invariant: planHandle must be one the configured family currently offers.
        var list = await ListPlansCoreAsync(ct);
        var plan = list.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            if (!list.IsComplete)
                throw new SubscriptionServiceException(SubscriptionFailure.Unavailable, "The subscription catalog could not be fully read; try again.");
            throw new SubscriptionServiceException(SubscriptionFailure.InvalidPlan, $"Unknown plan '{planHandle}'.");
        }
        if (!plan.Subscribable)
            throw new SubscriptionServiceException(SubscriptionFailure.PlanNotSubscribable,
                $"Plan '{plan.Handle}' requires a payment method, which this API does not collect.");

        var customerId = await EnsureCustomerAsync(userId, email, userName, ct);
        if (customerId is null)
            return new SubscribeResult(SubscribeOutcome.Pending, null, "Your account setup is being confirmed with the billing system. Retry shortly.");

        return await EnsureSubscriptionAsync(userId, plan, customerId.Value, ct);
    }

    // --------------------------------------------------------------- customer

    private async Task<int?> EnsureCustomerAsync(string userId, string email, string userName, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var link = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == userId, ct);

            if (link is null)
            {
                var claim = new MaxioCustomerLink { UserId = userId, Reference = userId };
                _db.MaxioCustomerLinks.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);          // CLAIM: primary key refuses a second claimant
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException) // ArgumentException: EF in-memory provider duplicate key
                {
                    _db.Entry(claim).State = EntityState.Detached;
                    continue;                                  // lost the race: reload the winner's row
                }
                return await CreateCustomerClaimedAsync(claim, email, userName, ct);   // SDK call follows the claim
            }

            if (link.Status == MaxioCustomerLink.Linked && link.MaxioCustomerId is not null)
                return link.MaxioCustomerId;

            if (link.Status == MaxioCustomerLink.Unknown || IsStale(link.CreatedUtc))
            {
                var id = await SettleCustomerAsync(link, throwIfAbsent: false);
                if (id is not null) return id;
                if (await _db.MaxioCustomerLinks.AsNoTracking().AnyAsync(l => l.UserId == userId, CancellationToken.None))
                    return null;      // still unresolved: pending
                continue;              // claim removed (customer proven absent): start over
            }

            throw new SubscriptionServiceException(SubscriptionFailure.Conflict, "A subscription request for this account is already in progress.");
        }
        throw new SubscriptionServiceException(SubscriptionFailure.Conflict, "A subscription request for this account is already in progress.");
    }

    private async Task<int?> CreateCustomerClaimedAsync(MaxioCustomerLink claim, string email, string userName, CancellationToken ct)
    {
        // Read first: a customer with this reference may exist from an earlier partial run (createCustomer.1).
        int? existing;
        try { existing = await ReadCustomerIdAsync(claim.Reference, ct); }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            await ReleaseCustomerClaimAsync(claim.UserId);
            throw Unavailable("Reading the billing customer failed", ex);
        }
        if (existing is not null)
        {
            await MarkCustomerLinkedAsync(claim.UserId, existing.Value);
            _logger.LogInformation("Reused Maxio customer {CustomerId}.", existing);
            return existing;
        }

        var (first, last) = DeriveNames(email, userName);
        try
        {
            var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = first,
                        LastName = last,
                        Email = email,
                        Reference = claim.Reference,
                    },
                },
            }, cancellationToken: ct);

            var id = response.Customer.Id;
            if (id is null) throw new InvalidOperationException("Maxio returned a customer without an id.");
            await MarkCustomerLinkedAsync(claim.UserId, id.Value);
            _logger.LogInformation("Created Maxio customer {CustomerId}.", id);
            return id;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or InvalidOperationException)
        {
            if (IsDefiniteRejection(ex, out var status))
            {
                await ReleaseCustomerClaimAsync(claim.UserId);
                _logger.LogWarning("Maxio refused customer creation (HTTP {Status}).", (int)status);
                throw Rejected(status, "The billing system rejected the customer details.", ex);
            }

            // Unknown outcome: the customer may exist. Settle in this catch before returning.
            _logger.LogError(ex, "Customer creation outcome unknown ({Type}); settling by reference.", ex.GetType().Name);
            return await SettleCustomerAsync(claim, throwIfAbsent: true);
        }
    }

    /// <summary>Re-reads Maxio by reference. Found -> linked; absent -> claim released; read failure -> row stays Unknown (null).</summary>
    private async Task<int?> SettleCustomerAsync(MaxioCustomerLink link, bool throwIfAbsent)
    {
        using var cts = new CancellationTokenSource(SettleBudget);   // fresh budget, independent of the exhausted one
        int? id;
        try
        {
            id = await ReadCustomerIdAsync(link.Reference, cts.Token);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            await SetCustomerStatusAsync(link.UserId, MaxioCustomerLink.Unknown);
            _logger.LogError(ex, "Could not settle Maxio customer outcome; left as Unknown.");
            return null;
        }

        if (id is not null)
        {
            await MarkCustomerLinkedAsync(link.UserId, id.Value);
            return id;
        }
        await ReleaseCustomerClaimAsync(link.UserId);
        if (throwIfAbsent) throw Unavailable("The billing customer was not created; retry is safe", null);
        return null;
    }

    private async Task<int?> ReadCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ----------------------------------------------------------- subscription

    private async Task<SubscribeResult> EnsureSubscriptionAsync(string userId, SubscriptionPlan plan, int customerId, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var link = await _db.MaxioSubscriptionLinks.AsNoTracking()
                .FirstOrDefaultAsync(l => l.UserId == userId && l.PlanHandle == plan.Handle, ct);

            if (link is null)
            {
                var claim = new MaxioSubscriptionLink { UserId = userId, PlanHandle = plan.Handle };
                _db.MaxioSubscriptionLinks.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);          // CLAIM: composite primary key (user, plan)
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException) // ArgumentException: EF in-memory provider duplicate key
                {
                    _db.Entry(claim).State = EntityState.Detached;
                    continue;
                }
                return await CreateSubscriptionClaimedAsync(claim, plan, customerId, ct);   // SDK call follows the claim
            }

            if (link.Status == MaxioSubscriptionLink.Active && link.MaxioSubscriptionId is not null)
            {
                var view = await ReadViewAsync(link, ct);
                return new SubscribeResult(SubscribeOutcome.Existing, view, "You are already subscribed to this plan.");
            }

            if (link.Status == MaxioSubscriptionLink.Unknown || IsStale(link.CreatedUtc))
            {
                if (await SettleSubscriptionAsync(link) is { } settled)
                    return new SubscribeResult(SubscribeOutcome.Existing, await ReadViewAsync(settled, ct), "You are already subscribed to this plan.");
                if (await _db.MaxioSubscriptionLinks.AsNoTracking().AnyAsync(l => l.UserId == userId && l.PlanHandle == plan.Handle, CancellationToken.None))
                    return new SubscribeResult(SubscribeOutcome.Pending, null, "Your subscription is being confirmed with the billing system.");
                continue;
            }

            throw new SubscriptionServiceException(SubscriptionFailure.Conflict, "A subscription request for this plan is already in progress.");
        }
        throw new SubscriptionServiceException(SubscriptionFailure.Conflict, "A subscription request for this plan is already in progress.");
    }

    private async Task<SubscribeResult> CreateSubscriptionClaimedAsync(MaxioSubscriptionLink claim, SubscriptionPlan plan, int customerId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        // No card is captured by this API: bill by invoice, paid out-of-band (createSubscription.19/.40).
                        PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                        Reference = claim.ClaimId.ToString("D"),
                    },
                },
            }, cancellationToken: ct);

            var sub = response.Subscription;
            if (sub?.Id is null) throw new InvalidOperationException("Maxio returned a subscription without an id.");

            await MarkSubscriptionActiveAsync(claim.UserId, claim.PlanHandle, sub.Id.Value);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} (state {State}).", sub.Id, sub.State?.Value);
            return new SubscribeResult(SubscribeOutcome.Created, ToView(sub, plan.Handle), null);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or InvalidOperationException)
        {
            if (IsDefiniteRejection(ex, out var status))
            {
                await ReleaseSubscriptionClaimAsync(claim.UserId, claim.PlanHandle);
                var detail = ex is ApiException<CreateSubscriptionError> typed && typed.Error.TryGetErrorListResponse1(out var list)
                    ? string.Join("; ", list.Errors) : "request refused";
                _logger.LogWarning("Maxio refused subscription creation (HTTP {Status}): {Detail}", (int)status, detail);
                throw Rejected(status, $"The billing system rejected the subscription: {detail}", ex);
            }

            // Unknown outcome: settle in this catch by searching the claim reference.
            _logger.LogError(ex, "Subscription creation outcome unknown ({Type}); settling by reference.", ex.GetType().Name);
            var settled = await SettleSubscriptionAsync(claim);
            if (settled is not null)
                return new SubscribeResult(SubscribeOutcome.Created, await ReadViewAsync(settled, CancellationToken.None), null);

            var stillThere = await _db.MaxioSubscriptionLinks.AsNoTracking()
                .AnyAsync(l => l.UserId == claim.UserId && l.PlanHandle == claim.PlanHandle, CancellationToken.None);
            if (stillThere)
                return new SubscribeResult(SubscribeOutcome.Pending, null, "Your subscription is being confirmed with the billing system.");
            throw Unavailable("The subscription was not created; retry is safe", ex);
        }
    }

    /// <summary>Finds the subscription by the claim reference. Found -> Active; 404 -> claim released; failure -> Unknown.</summary>
    private async Task<MaxioSubscriptionLink?> SettleSubscriptionAsync(MaxioSubscriptionLink link)
    {
        using var cts = new CancellationTokenSource(SettleBudget);
        try
        {
            var r = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = link.ClaimId.ToString("D") }, cancellationToken: cts.Token);
            var id = r.Subscription?.Id;
            if (id is not null)
            {
                await MarkSubscriptionActiveAsync(link.UserId, link.PlanHandle, id.Value);
                return new MaxioSubscriptionLink
                {
                    UserId = link.UserId, PlanHandle = link.PlanHandle, ClaimId = link.ClaimId,
                    MaxioSubscriptionId = id, Status = MaxioSubscriptionLink.Active,
                };
            }
            await SetSubscriptionStatusAsync(link.UserId, link.PlanHandle, MaxioSubscriptionLink.Unknown);
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            await ReleaseSubscriptionClaimAsync(link.UserId, link.PlanHandle);   // proven absent
            return null;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            await SetSubscriptionStatusAsync(link.UserId, link.PlanHandle, MaxioSubscriptionLink.Unknown);
            _logger.LogError(ex, "Could not settle Maxio subscription outcome; left as Unknown.");
            return null;
        }
    }

    // ---------------------------------------------------------- my-subscriptions

    public async Task<IReadOnlyList<SubscriptionView>> ListMySubscriptionsAsync(string userId, CancellationToken ct)
    {
        using var cts = Budget(ct, ReadBudget);
        ct = cts.Token;

        var links = await _db.MaxioSubscriptionLinks.AsNoTracking().Where(l => l.UserId == userId).OrderBy(l => l.CreatedUtc).ToListAsync(ct);
        var views = new List<SubscriptionView>();
        foreach (var l in links)
        {
            MaxioSubscriptionLink? link = l;
            if (link.MaxioSubscriptionId is null && (link.Status == MaxioSubscriptionLink.Unknown || IsStale(link.CreatedUtc)))
                link = await SettleSubscriptionAsync(link);   // sweep: settle before reporting
            if (link is null)
            {
                // Proven absent (claim released) -> skip; still unresolved -> report as unconfirmed.
                if (await _db.MaxioSubscriptionLinks.AsNoTracking().AnyAsync(x => x.UserId == userId && x.PlanHandle == l.PlanHandle, CancellationToken.None))
                    views.Add(new SubscriptionView(l.PlanHandle, null, null, "unconfirmed", null, null, Available: false));
                continue;
            }
            views.Add(link.MaxioSubscriptionId is null
                ? new SubscriptionView(link.PlanHandle, null, null, "unconfirmed", null, null, Available: false)
                : await ReadViewAsync(link, ct));
        }
        return views;
    }

    private async Task<SubscriptionView> ReadViewAsync(MaxioSubscriptionLink link, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = link.MaxioSubscriptionId!.Value }, cancellationToken: ct);
            return r.Subscription is null ? Missing(link) : ToView(r.Subscription, link.PlanHandle);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Reading Maxio subscription {SubscriptionId} failed ({Type}).", link.MaxioSubscriptionId, ex.GetType().Name);
            return Missing(link);
        }
    }

    private static SubscriptionView Missing(MaxioSubscriptionLink link) =>
        new(link.PlanHandle, null, null, null, null, link.MaxioSubscriptionId, Available: false);

    private static SubscriptionView ToView(Subscription s, string planHandle) => new(
        s.Product?.Handle ?? planHandle,
        s.Product?.Name,
        s.Product?.PriceInCents ?? s.ProductPriceInCents,
        s.State?.Value,
        s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        s.Id);

    // ----------------------------------------------------------------- helpers

    private static CancellationTokenSource Budget(CancellationToken ct, TimeSpan budget)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);
        return cts;
    }

    private static bool IsStale(DateTime createdUtc) => DateTime.UtcNow - createdUtc > StaleClaimAge;

    /// <summary>A 4xx answer means Maxio did not act. Anything else (5xx, transport, timeout, unreadable 2xx, cancellation) is an unknown outcome.</summary>
    private static bool IsDefiniteRejection(Exception ex, out HttpStatusCode status)
    {
        if (ex is ApiException api && (int)api.StatusCode is >= 400 and < 500)
        {
            status = api.StatusCode;
            return true;
        }
        status = default;
        return false;
    }

    private static SubscriptionServiceException Rejected(HttpStatusCode status, string message, Exception inner) =>
        (int)status is 400 or 422
            ? new SubscriptionServiceException(SubscriptionFailure.ProviderRejected, message, inner)
            : new SubscriptionServiceException(SubscriptionFailure.Unavailable, "The billing system is temporarily unavailable.", inner);

    private static SubscriptionServiceException Unavailable(string message, Exception? inner) =>
        new(SubscriptionFailure.Unavailable, message + ".", inner);

    private static (string First, string Last) DeriveNames(string email, string userName)
    {
        var source = string.IsNullOrWhiteSpace(email) ? userName : email;
        var local = source.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : "eShop";
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Customer";
        return (first, last);
    }

    // State changes after an SDK call use CancellationToken.None: the call budget may be exhausted.

    private async Task MarkCustomerLinkedAsync(string userId, int customerId)
    {
        var row = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.UserId == userId, CancellationToken.None);
        if (row is null) return;
        row.MaxioCustomerId = customerId;
        row.Status = MaxioCustomerLink.Linked;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task SetCustomerStatusAsync(string userId, string status)
    {
        var row = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.UserId == userId, CancellationToken.None);
        if (row is null) return;
        row.Status = status;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseCustomerClaimAsync(string userId)
    {
        var row = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.UserId == userId && l.Status != MaxioCustomerLink.Linked, CancellationToken.None);
        if (row is null) return;
        _db.MaxioCustomerLinks.Remove(row);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateConcurrencyException) { _db.Entry(row).State = EntityState.Detached; }
    }

    private async Task MarkSubscriptionActiveAsync(string userId, string planHandle, int subscriptionId)
    {
        var row = await _db.MaxioSubscriptionLinks.FirstOrDefaultAsync(l => l.UserId == userId && l.PlanHandle == planHandle, CancellationToken.None);
        if (row is null) return;
        row.MaxioSubscriptionId = subscriptionId;
        row.Status = MaxioSubscriptionLink.Active;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task SetSubscriptionStatusAsync(string userId, string planHandle, string status)
    {
        var row = await _db.MaxioSubscriptionLinks.FirstOrDefaultAsync(l => l.UserId == userId && l.PlanHandle == planHandle, CancellationToken.None);
        if (row is null) return;
        row.Status = status;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseSubscriptionClaimAsync(string userId, string planHandle)
    {
        var row = await _db.MaxioSubscriptionLinks.FirstOrDefaultAsync(l => l.UserId == userId && l.PlanHandle == planHandle && l.Status != MaxioSubscriptionLink.Active, CancellationToken.None);
        if (row is null) return;
        _db.MaxioSubscriptionLinks.Remove(row);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateConcurrencyException) { _db.Entry(row).State = EntityState.Detached; }
    }
}
