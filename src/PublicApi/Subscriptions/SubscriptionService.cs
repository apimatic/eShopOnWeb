using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscribe flow on top of Maxio. Every write follows: claim (local store, primary key) -> SDK call -> record result.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan OverallBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(2);
    // Writes are never resent by this app; the SDK may only resend on 408/425/429/503.
    private static readonly RequestOptions SingleAttempt = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, CatalogContext db,
        IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Bound(ct);
        try
        {
            return await FetchPlansAsync(cts.Token);
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    private async Task<PlanList> FetchPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    IncludeArchived = false,
                    Page = page,
                    PerPage = PerPage
                }, cancellationToken: ct);

            foreach (var item in products)
            {
                var p = item.Product;
                if (p.ArchivedAt is not null || string.IsNullOrEmpty(p.Handle)) continue;
                plans.Add(new PlanDto(p.Handle, p.Name ?? p.Handle, p.Description, p.PriceInCents ?? 0,
                    (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value));
            }

            if (products.Count < PerPage) break;
            if (page == MaxPages) truncated = true;
        }
        return new PlanList(plans, truncated);
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, string? firstName, string? lastName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new SubscriptionException(HttpStatusCode.Unauthorized, "The token carries no user identity.");
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(HttpStatusCode.UnprocessableEntity, "planHandle is required.");

        var userKey = userName.Trim().ToLowerInvariant();
        _db.ChangeTracker.Clear(); // claims must be evaluated against the store, not a stale identity map
        using var cts = Bound(ct);
        var token = cts.Token;

        // Cross-operation invariant: the plan must be one this app offers (listed for the family).
        PlanList offered;
        try { offered = await FetchPlansAsync(token); }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException) { throw Translate(ex); }

        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new SubscriptionException(HttpStatusCode.UnprocessableEntity,
                offered.Truncated
                    ? "The plan could not be verified because the plan list was truncated."
                    : $"'{planHandle}' is not an available subscription plan.");
        }

        var customerId = await EnsureCustomerAsync(userKey, firstName, lastName, token);
        return await EnsureSubscriptionAsync(userKey, plan, customerId, token);
    }

    private async Task<int> EnsureCustomerAsync(string userKey, string? firstName, string? lastName, CancellationToken ct)
    {
        var link = new MaxioCustomerLink { UserId = userKey, Status = ClaimStatus.InProgress, CreatedUtc = DateTime.UtcNow };
        _db.MaxioCustomerLinks.Add(link);
        try
        {
            await _db.SaveChangesAsync(ct); // the claim: primary key on UserId
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.ChangeTracker.Clear();
            var existing = await _db.MaxioCustomerLinks.FirstAsync(l => l.UserId == userKey, ct);
            if (existing.Status == ClaimStatus.Completed && existing.MaxioCustomerId is int known)
                return known;
            if (existing.Status == ClaimStatus.InProgress && DateTime.UtcNow - existing.CreatedUtc < StaleClaimAge)
                throw new SubscriptionException(HttpStatusCode.Conflict, "A subscription request for this user is already in progress.");
            // Stale or unknown claim: take it over (the read-before-create below reconciles).
            existing.Status = ClaimStatus.InProgress;
            existing.CreatedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            link = existing;
        }

        try
        {
            var id = await ReadOrCreateCustomerAsync(userKey, firstName, lastName, ct);
            link.MaxioCustomerId = id;
            link.Status = ClaimStatus.Completed;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Maxio customer {CustomerId} linked to user claim", id);
            return id;
        }
        catch (SubscriptionException ex) when (ex.OutcomeUnknown)
        {
            link.Status = ClaimStatus.Unknown;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (Exception)
        {
            // The provider refused (or we were cancelled before the write was settled): release the claim.
            _db.MaxioCustomerLinks.Remove(link);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<int> ReadOrCreateCustomerAsync(string userKey, string? firstName, string? lastName, CancellationToken ct)
    {
        var existing = await TryReadCustomerAsync(userKey, ct);
        if (existing is int id) return id;

        var local = userKey.Contains('@') ? userKey[..userKey.IndexOf('@')] : userKey;
        var request = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(firstName) ? local : firstName.Trim(),
                    LastName = string.IsNullOrWhiteSpace(lastName) ? "Customer" : lastName.Trim(),
                    Email = userKey,
                    Reference = userKey
                }
            }
        };

        try
        {
            var response = await _client.Customers.CreateCustomer(request, SingleAttempt, ct);
            return response.Customer.Id
                ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Maxio returned a customer without an id.", outcomeUnknown: true);
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            var translated = Translate(ex);
            if (!translated.OutcomeUnknown) throw translated;

            // The write may have landed: settle it by re-reading with the reference we sent.
            _logger.LogWarning("CreateCustomer outcome unknown ({Type}); reconciling by reference", ex.GetType().Name);
            int? found;
            try { found = await TryReadCustomerAsync(userKey, ct); }
            catch (SubscriptionException) { throw translated; } // re-read failed too: still unknown
            if (found is int foundId) return foundId;
            throw new SubscriptionException(HttpStatusCode.ServiceUnavailable,
                "Creating the customer did not complete; please retry.", ex);
        }
    }

    private async Task<int?> TryReadCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(string userKey, PlanDto plan, int customerId, CancellationToken ct)
    {
        var reference = $"{userKey}:{plan.Handle}";
        var claim = new MaxioSubscriptionClaim
        {
            UserId = userKey,
            PlanHandle = plan.Handle,
            Status = ClaimStatus.InProgress,
            Reference = reference,
            CreatedUtc = DateTime.UtcNow
        };
        _db.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct); // the claim: composite primary key (UserId, PlanHandle)
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.ChangeTracker.Clear();
            var existing = await _db.MaxioSubscriptionClaims.FirstAsync(c => c.UserId == userKey && c.PlanHandle == plan.Handle, ct);
            var fresh = existing.Status == ClaimStatus.InProgress && DateTime.UtcNow - existing.CreatedUtc < StaleClaimAge;
            if (fresh)
                throw new SubscriptionException(HttpStatusCode.Conflict, "A subscription request for this plan is already in progress.");

            // Completed, stale or unknown: Maxio is the record - look it up by our reference.
            var found = await FindByReferenceAsync(existing.Reference, ct);
            if (found is not null)
            {
                if (existing.Status != ClaimStatus.Completed)
                {
                    existing.Status = ClaimStatus.Completed;
                    existing.MaxioSubscriptionId = found.Id;
                    await _db.SaveChangesAsync(ct);
                }
                return new SubscribeResult(ToDto(found, plan), false);
            }
            if (existing.Status == ClaimStatus.Completed)
                throw new SubscriptionException(HttpStatusCode.BadGateway, "The subscription could not be found at Maxio.");

            existing.Status = ClaimStatus.InProgress;
            existing.CreatedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            claim = existing;
        }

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
                        Reference = reference,
                        // Plans need no payment method: bill by invoice instead of capturing a card.
                        PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
                    }
                }
            }, SingleAttempt, ct);

            var sub = response.Subscription
                ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Maxio returned no subscription.", outcomeUnknown: true);
            return await CompleteAsync(claim, sub, plan, true);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var detail = ex.Error.TryGetErrorListResponse1(out var list) ? string.Join("; ", list.Errors) : null;
            return await HandleCreateFailureAsync(claim, plan, Translate(ex, detail), ex, ct);
        }
        catch (SubscriptionException ex)
        {
            return await HandleCreateFailureAsync(claim, plan, ex, ex, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return await HandleCreateFailureAsync(claim, plan, Translate(ex), ex, ct);
        }
    }

    // Settles the failing CreateSubscription write in its own catch: it either returns the reconciled
    // result or throws - it never reports a plain failure for an ambiguous write.
    private async Task<SubscribeResult> HandleCreateFailureAsync(MaxioSubscriptionClaim claim, PlanDto plan,
        SubscriptionException translated, Exception original, CancellationToken ct)
    {
        if (!translated.OutcomeUnknown)
        {
            // Provider refused: release the claim so a corrected retry can proceed.
            _db.MaxioSubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw translated;
        }

        _logger.LogWarning("CreateSubscription outcome unknown ({Type}); reconciling by reference", original.GetType().Name);
        Subscription? found;
        try { found = await FindByReferenceAsync(claim.Reference, ct); }
        catch (Exception)
        {
            claim.Status = ClaimStatus.Unknown;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw translated;
        }

        if (found is not null)
            return await CompleteAsync(claim, found, plan, true);

        _db.MaxioSubscriptionClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
        throw new SubscriptionException(HttpStatusCode.ServiceUnavailable,
            "Creating the subscription did not complete; it is safe to retry.", original);
    }

    private async Task<SubscribeResult> CompleteAsync(MaxioSubscriptionClaim claim, Subscription sub, PlanDto plan, bool created)
    {
        claim.MaxioSubscriptionId = sub.Id;
        claim.Status = ClaimStatus.Completed;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Subscription {SubscriptionId} recorded for plan {Plan}", sub.Id, plan.Handle);
        return new SubscribeResult(ToDto(sub, plan), created);
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    // ------------------------------------------------------- my-subscriptions

    public async Task<MySubscriptionsResult> ListMySubscriptionsAsync(string userName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new SubscriptionException(HttpStatusCode.Unauthorized, "The token carries no user identity.");
        var userKey = userName.Trim().ToLowerInvariant();
        using var cts = Bound(ct);

        var claims = await _db.MaxioSubscriptionClaims.AsNoTracking()
            .Where(c => c.UserId == userKey && c.Status == ClaimStatus.Completed && c.MaxioSubscriptionId != null)
            .ToListAsync(cts.Token);
        var link = await _db.MaxioCustomerLinks.AsNoTracking()
            .FirstOrDefaultAsync(l => l.UserId == userKey && l.MaxioCustomerId != null, cts.Token);
        if (claims.Count == 0 || link?.MaxioCustomerId is not int customerId)
            return new MySubscriptionsResult(Array.Empty<SubscriptionDto>());

        IReadOnlyList<SubscriptionResponse> remote;
        try
        {
            remote = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cts.Token);
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }

        var byId = remote.Where(r => r.Subscription?.Id is not null)
            .GroupBy(r => r.Subscription!.Id!.Value)
            .ToDictionary(g => g.Key, g => g.First().Subscription!);
        var result = claims.Select(c => byId.TryGetValue(c.MaxioSubscriptionId!.Value, out var sub)
                ? ToDto(sub, null, c.PlanHandle)
                : new SubscriptionDto(c.MaxioSubscriptionId, c.PlanHandle, null, null, null, null, null, "unavailable", null, c.Reference))
            .ToList();
        return new MySubscriptionsResult(result);
    }

    // ---------------------------------------------------------------- helpers

    // A primary-key refusal: DbUpdateException on relational stores; the in-memory provider throws
    // ArgumentException ("An item with the same key has already been added").
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException || ex is ArgumentException;

    private static CancellationTokenSource Bound(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(OverallBudget);
        return cts;
    }

    private static SubscriptionDto ToDto(Subscription sub, PlanDto? plan, string? planHandle = null)
    {
        var product = sub.Product;
        var price = product?.PriceInCents ?? plan?.PriceInCents;
        return new SubscriptionDto(
            sub.Id,
            product?.Handle ?? plan?.Handle ?? planHandle ?? string.Empty,
            product?.Name ?? plan?.Name,
            price,
            price / 100m,
            product?.Interval ?? plan?.Interval,
            product?.IntervalUnit?.Value ?? plan?.IntervalUnit,
            sub.State?.Value ?? "unknown",
            sub.NextAssessmentAt,
            sub.Reference ?? string.Empty);
    }

    /// <summary>One ladder converting SDK failures into caller-safe failures with distinct statuses.</summary>
    private SubscriptionException Translate(Exception ex, string? detail = null)
    {
        switch (ex)
        {
            case SubscriptionException se:
                return se;
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Unreadable Maxio response (HTTP {Status})", (int)rde.StatusCode);
                // A 2xx we cannot read leaves the write's outcome unknown; an unreadable error body is a refusal.
                return new SubscriptionException(HttpStatusCode.BadGateway, "Maxio returned a response that could not be processed.", rde,
                    outcomeUnknown: (int)rde.StatusCode is >= 200 and < 300);
            case ApiException api:
                var status = (int)api.StatusCode;
                _logger.LogWarning("Maxio returned HTTP {Status}: {Detail}", status, detail);
                if (status is 401 or 403)
                    return new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unavailable.", api);
                if (status == 429)
                    return new SubscriptionException(HttpStatusCode.ServiceUnavailable, "Billing provider is busy; retry later.", api);
                if (status is >= 400 and < 500)
                    return new SubscriptionException(HttpStatusCode.UnprocessableEntity,
                        string.IsNullOrWhiteSpace(detail) ? "Maxio rejected the request." : $"Maxio rejected the request: {detail}", api);
                return new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider error.", api, outcomeUnknown: true);
            case SdkConnectionException conn: // includes SdkTimeoutException
                _logger.LogError(conn, "Maxio connection failure");
                return new SubscriptionException(HttpStatusCode.ServiceUnavailable, "Billing provider is unreachable.", conn, outcomeUnknown: true);
            case AuthSchemeException auth:
                _logger.LogError(auth, "Maxio credentials are missing or unusable");
                return new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unavailable.", auth);
            default:
                _logger.LogError(ex, "Unexpected failure calling Maxio");
                return new SubscriptionException(HttpStatusCode.BadGateway, "Unexpected failure calling the billing provider.", ex);
        }
    }
}
