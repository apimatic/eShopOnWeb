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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class PlanListing
{
    public List<SubscriptionPlanDto> Plans { get; init; } = new();
    public bool IsComplete { get; init; } = true;
}

/// <summary>
/// Plan listing / subscribe / my-subscriptions backed by Maxio Advanced Billing (system of record).
/// Subscribe order: validate plan -> CLAIM (app store, PK = user id) -> ensure customer -> create subscription -> record.
/// </summary>
public class SubscriptionService
{
    private const int PerPage = 100;
    private const int MaxPages = 50;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PendingClaimExpiry = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, CatalogContext db,
        UserManager<ApplicationUser> userManager, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _db = db;
        _userManager = userManager;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanListing> ListPlansAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            var plans = new List<SubscriptionPlanDto>();
            var complete = false;
            for (var page = 1; page <= MaxPages; page++)
            {
                var items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: cts.Token);

                foreach (var item in items)
                {
                    var p = item?.Product;
                    if (p?.Handle is null || p.ArchivedAt is not null) continue;
                    var cents = p.PriceInCents ?? 0;
                    plans.Add(new SubscriptionPlanDto
                    {
                        Handle = p.Handle,
                        Name = p.Name,
                        Description = p.Description,
                        PriceInCents = cents,
                        Price = cents / 100m,
                        Interval = p.Interval,
                        IntervalUnit = p.IntervalUnit?.Value,
                    });
                }

                if (items.Count < PerPage) { complete = true; break; }
            }
            return new PlanListing { Plans = plans, IsComplete = complete };
        }
        catch (Exception ex) when (ex is not SubscriptionException && !ct.IsCancellationRequested)
        {
            throw Translate(ex, "list plans", wrote: false);
        }
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string userId, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.", true);

        // Invariant: the handle must be one this application offers (the family's plan list),
        // not merely a handle that exists somewhere in Maxio.
        var listing = await ListPlansAsync(ct);
        if (!listing.IsComplete)
            throw new SubscriptionException(503, "The plan catalog could not be fully read; try again later.", true);
        var plan = listing.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            _logger.LogWarning("Subscribe rejected: plan {Plan} is not offered", planHandle);
            throw new SubscriptionException(400, $"Unknown plan '{planHandle}'.", true);
        }

        // CLAIM first: the app-owned store (PK = userId) refuses the second caller before any Maxio write.
        var claim = new SubscriptionClaim { UserId = userId, PlanHandle = plan.Handle, Status = SubscriptionClaim.PendingStatus };
        try
        {
            _db.SubscriptionClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return await HandleExistingClaimAsync(userId, ex, ct);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            claim.MaxioCustomerId = await EnsureCustomerAsync(userId, cts.Token);
            var subscription = await CreateSubscriptionAsync(userId, plan.Handle, claim.MaxioCustomerId.Value, cts.Token);
            await CompleteClaimAsync(claim, subscription, CancellationToken.None);
            _logger.LogInformation("User {User} subscribed to {Plan}: Maxio subscription {SubscriptionId} state {State}",
                userId, plan.Handle, subscription.Id, subscription.State?.Value);
            return Map(subscription, plan.Handle);
        }
        catch (SubscriptionException ex) when (ex.Definitive)
        {
            await ReleaseClaimAsync(claim);
            throw;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Budget exhausted or caller left: a write may have landed; claim stays Pending and is reconciled later.
            throw new SubscriptionException(504, "The billing system did not answer in time; the subscription outcome will be reconciled.");
        }
    }

    private async Task<SubscriptionDto> HandleExistingClaimAsync(string userId, Exception cause, CancellationToken ct)
    {
        var existing = await _db.SubscriptionClaims.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId, ct)
            ?? throw new SubscriptionException(500, "Could not record the subscription request.", false, cause);

        _logger.LogWarning("Duplicate subscribe by {User} refused (existing claim {Status})", userId, existing.Status);

        if (existing.Status == SubscriptionClaim.ActiveStatus && existing.MaxioSubscriptionId is int sid)
            return await ReadAsync(sid, existing.PlanHandle, ct);

        if (await TryReconcileAsync(existing, ct) is { } reconciled)
            return reconciled;

        if (DateTimeOffset.UtcNow - existing.CreatedAt > PendingClaimExpiry)
        {
            // Nothing exists at Maxio for this reference and the earlier attempt is long over: free the claim.
            var stale = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.UserId == userId && c.Status == SubscriptionClaim.PendingStatus, ct);
            if (stale is not null) { _db.SubscriptionClaims.Remove(stale); await _db.SaveChangesAsync(ct); }
            throw new SubscriptionException(409, "A previous attempt did not complete; please retry.");
        }
        throw new SubscriptionException(409, "A subscription request for this user is already in progress.");
    }

    private async Task<int> EnsureCustomerAsync(string userId, CancellationToken ct)
    {
        var found = await FindCustomerAsync(userId, ct);
        if (found is int id) return id;

        var user = await _userManager.FindByNameAsync(userId);
        var email = user?.Email ?? userId;
        var local = email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                        LastName = "(eShopOnWeb)",
                        Email = email,
                        Reference = userId,
                    }
                }
            }, cancellationToken: ct);
            return created.Customer.Id ?? throw new SubscriptionException(502, "Maxio returned a customer without an id.");
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            // The customer may exist: settle by re-reading with the reference we sent.
            if (await FindCustomerAsync(userId, ct) is int rid) return rid;
            throw Translate(ex, "create customer", wrote: true);
        }
        catch (Exception ex) when (ex is not SubscriptionException && !ct.IsCancellationRequested)
        {
            throw Translate(ex, "create customer", wrote: true);
        }
    }

    private async Task<int?> FindCustomerAsync(string userId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userId }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // no customer with that reference yet
        }
        catch (Exception ex) when (ex is not SubscriptionException && !ct.IsCancellationRequested)
        {
            throw Translate(ex, "look up customer", wrote: false);
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(string userId, string planHandle, int customerId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        Reference = userId,
                        // Plans do not require a payment method: bill by invoice (remittance) instead of auto-charging a card.
                        PaymentCollectionMethod = CollectionMethod.Remittance,
                    }
                }
            }, cancellationToken: ct);
            return response.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription.");
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var detail = ex.Error.TryGetErrorListResponse1(out var list) ? string.Join("; ", list.Errors) : $"HTTP {(int)ex.StatusCode}";
            _logger.LogError("Maxio refused subscription for {User}: HTTP {Status} {Detail}", userId, (int)ex.StatusCode, detail);
            var status = (int)ex.StatusCode;
            throw new SubscriptionException(status == 422 ? 422 : 502, $"The billing system refused the subscription: {detail}",
                definitive: status is >= 400 and < 500 && status is not 408 and not 429, inner: ex);
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            // The subscription may exist: settle by re-reading with the reference we sent.
            var found = await FindByReferenceAsync(userId, ct);
            if (found is not null) return found;
            throw Translate(ex, "create subscription", wrote: true);
        }
        catch (Exception ex) when (ex is not SubscriptionException && !ct.IsCancellationRequested)
        {
            throw Translate(ex, "create subscription", wrote: true);
        }
    }

    private static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException
        || ex is ResponseDeserializationException { StatusCode: >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices };

    private async Task<Subscription?> FindByReferenceAsync(string userId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = userId }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not reconcile subscription for {User}", userId);
            return null;
        }
    }

    private async Task<SubscriptionDto?> TryReconcileAsync(SubscriptionClaim existing, CancellationToken ct)
    {
        var found = await FindByReferenceAsync(existing.UserId, ct);
        if (found?.Id is null) return null;
        var tracked = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.UserId == existing.UserId, ct);
        if (tracked is not null) await CompleteClaimAsync(tracked, found, ct);
        return Map(found, existing.PlanHandle);
    }

    private async Task CompleteClaimAsync(SubscriptionClaim claim, Subscription subscription, CancellationToken ct)
    {
        claim.Status = SubscriptionClaim.ActiveStatus;
        claim.MaxioCustomerId ??= subscription.Customer?.Id;
        claim.MaxioSubscriptionId = subscription.Id;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseClaimAsync(SubscriptionClaim claim)
    {
        try
        {
            _db.SubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to release subscription claim for {User}", claim.UserId);
        }
    }

    // ----------------------------------------------------------- my subs

    public async Task<List<SubscriptionDto>> ListMineAsync(string userId, CancellationToken ct)
    {
        var claim = await _db.SubscriptionClaims.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId, ct);
        if (claim is null) return new();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        if (claim.Status == SubscriptionClaim.ActiveStatus && claim.MaxioSubscriptionId is int sid)
            return new() { await ReadAsync(sid, claim.PlanHandle, cts.Token) };

        var reconciled = await TryReconcileAsync(claim, cts.Token);
        return reconciled is null ? new() : new() { reconciled };
    }

    private async Task<SubscriptionDto> ReadAsync(int subscriptionId, string fallbackPlanHandle, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            return Map(r.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription."), fallbackPlanHandle);
        }
        catch (Exception ex) when (ex is not SubscriptionException && !ct.IsCancellationRequested)
        {
            throw Translate(ex, "read subscription", wrote: false);
        }
    }

    // ------------------------------------------------------------- helpers

    private static SubscriptionDto Map(Subscription s, string planHandle) => new()
    {
        PlanHandle = s.Product?.Handle ?? planHandle,
        PlanName = s.Product?.Name,
        Price = (s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0) / 100m,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        State = s.State?.Value ?? "unknown",
        NextBillingDate = s.NextAssessmentAt,
        MaxioSubscriptionId = s.Id,
    };

    /// <summary>Maps SDK failures to caller-safe errors; never leaks SDK type names or bodies.</summary>
    private SubscriptionException Translate(Exception ex, string what, bool wrote)
    {
        switch (ex)
        {
            case ApiException api:
                var code = (int)api.StatusCode;
                _logger.LogError("Maxio {What} failed: HTTP {Status}", what, code);
                var refused = code is >= 400 and < 500 && code is not 408 and not 429;
                return new SubscriptionException(code == 422 ? 422 : 502, $"The billing system failed to {what} (HTTP {code}).",
                    definitive: !wrote || refused, inner: ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio {What} timed out", what);
                return new SubscriptionException(504, $"The billing system did not answer in time ({what}).", !wrote, ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio {What} connection failure", what);
                return new SubscriptionException(502, $"The billing system is unreachable ({what}).", !wrote, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials unavailable");
                return new SubscriptionException(502, "The billing system is not available.", true, ex);
            default:
                _logger.LogError(ex, "Unexpected failure during {What}", what);
                return new SubscriptionException(502, $"The billing system failed to {what}.", !wrote, ex);
        }
    }
}
