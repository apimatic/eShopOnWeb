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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing is the system of record. Duplicate prevention: a claim row (primary key = user) is
/// inserted BEFORE any Maxio call; only the claim winner reaches Maxio.
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 50;
    private static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    // A claim still unsettled after this long is considered abandoned and may be taken over.
    private static readonly TimeSpan StaleClaimAfter = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, CatalogContext db,
        IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings.Value;
        _logger = logger;
    }

    public string? DefaultPlanHandle => string.IsNullOrWhiteSpace(_settings.DefaultPlanHandle) ? null : _settings.DefaultPlanHandle;

    // ---------------------------------------------------------------- plans

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken)
    {
        using var cts = Budget(ReadBudget, cancellationToken);
        try
        {
            return await ListPlansCoreAsync(cts.Token);
        }
        catch (Exception ex) when (IsSdkFailure(ex))
        {
            throw Translate(ex, "listing plans");
        }
    }

    private async Task<SubscriptionPlanList> ListPlansCoreAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize
                }, cancellationToken: ct);

            foreach (var item in batch)
            {
                var p = item?.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new SubscriptionPlan(p.Handle, p.Name ?? p.Handle, p.Description,
                    (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value));
            }

            if (batch.Count < PlanPageSize) break;
            if (page >= MaxPlanPages) { truncated = true; break; }
        }
        return new SubscriptionPlanList(plans, truncated);
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionInfo> SubscribeAsync(string userKey, string planHandle, CancellationToken cancellationToken)
    {
        using var cts = Budget(SubscribeBudget, cancellationToken);
        var ct = cts.Token;
        try
        {
            // Invariant: the plan must be one the configured family currently offers.
            var offered = await ListPlansCoreAsync(ct);
            var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
            if (plan is null)
                throw new SubscriptionException(400, $"Plan '{planHandle}' is not available. Use GET /api/subscription-plans.");

            // 1. claim (before any write to Maxio)
            var claim = new SubscriptionClaim(userKey, plan.Handle);
            var reconcileFirst = false;
            if (!await TryClaimAsync(claim, ct))
            {
                var (existing, settled) = await HandleLostClaimAsync(userKey, plan, ct);
                if (settled is not null) return settled;
                claim = existing!;
                reconcileFirst = true;
            }
            _logger.LogInformation("Subscription claim held for user {UserKey}, plan {Plan}", userKey, claim.PlanHandle);

            // 2. Maxio customer (find-or-create by reference = user key)
            if (claim.MaxioCustomerId is null)
            {
                claim.SetCustomer(await EnsureCustomerAsync(claim, ct));
                await _db.SaveChangesAsync(ct);
            }

            // 3. Maxio subscription
            Subscription? sub = null;
            if (reconcileFirst)
                sub = await FindByReferenceAsync(claim.SubscriptionReference, ct);
            sub ??= await CreateSubscriptionAsync(claim, ct);

            // 4. record the result
            claim.Complete(sub.Id!.Value);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Subscription {SubscriptionId} ({State}) recorded for user {UserKey}", sub.Id, sub.State?.Value, userKey);
            return Map(sub, claim.PlanHandle);
        }
        catch (Exception ex) when (IsSdkFailure(ex))
        {
            throw Translate(ex, "subscribing");
        }
    }

    private async Task<bool> TryClaimAsync(SubscriptionClaim claim, CancellationToken ct)
    {
        try
        {
            _db.SubscriptionClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear(); // the second claim was refused by the primary key
            return false;
        }
    }

    private async Task<(SubscriptionClaim? Existing, SubscriptionInfo? Settled)> HandleLostClaimAsync(
        string userKey, SubscriptionPlan plan, CancellationToken ct)
    {
        var existing = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.UserKey == userKey, ct);
        if (existing is null) // released between our insert and our read
            throw new DuplicateException("A subscription request for this user was just processed. Please retry.");

        if (existing.PlanHandle != plan.Handle)
            throw new DuplicateException($"User already has a subscription request for plan '{existing.PlanHandle}'.");

        if (existing.Status == SubscriptionClaimStatus.Completed)
            return (null, await ReadAsync(existing.MaxioSubscriptionId!.Value, existing.PlanHandle, ct)); // idempotent

        // Claimed: the first request may have created the subscription but not recorded it.
        var reconciled = await ReconcileAsync(existing, ct);
        if (reconciled is not null) return (null, reconciled);

        if (DateTimeOffset.UtcNow - existing.CreatedAtUtc < StaleClaimAfter)
            throw new DuplicateException("A subscription request for this user is already in progress.");

        try
        {
            existing.TakeOver();
            await _db.SaveChangesAsync(ct); // concurrency token: only one taker wins
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            throw new DuplicateException("A subscription request for this user is already in progress.");
        }
        return (existing, null);
    }

    private async Task<int> EnsureCustomerAsync(SubscriptionClaim claim, CancellationToken ct)
    {
        var existing = await TryReadCustomerAsync(claim.UserKey, ct);
        if (existing is not null) return existing.Value;

        var (first, last) = SplitName(claim.UserKey);
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = first,
                        LastName = last,
                        Email = claim.UserKey,
                        Reference = claim.UserKey
                    }
                }
            }, cancellationToken: ct);
            return created.Customer.Id ?? throw new SubscriptionException(502, "Billing provider returned no customer id.");
        }
        catch (Exception ex) when (IsSdkFailure(ex) && IsUnknownOutcome(ex))
        {
            // Outcome unknown: settle by re-reading with the reference we sent.
            var found = await TryReadCustomerAsync(claim.UserKey, ct);
            if (found is not null) return found.Value;
            await ReleaseClaimAsync(claim); // safe: customer create is find-or-create by reference
            throw;
        }
        catch (Exception ex) when (IsSdkFailure(ex))
        {
            await ReleaseClaimAsync(claim); // definite refusal
            throw;
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(SubscriptionClaim claim, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = claim.PlanHandle,
                        CustomerId = claim.MaxioCustomerId,
                        PaymentCollectionMethod = CollectionMethodFor(_settings.PaymentCollectionMethod),
                        Reference = claim.SubscriptionReference
                    }
                }
            }, cancellationToken: ct);
            return response.Subscription is { Id: not null } s
                ? s
                : throw new SubscriptionException(502, "Billing provider returned no subscription.");
        }
        catch (Exception ex) when (IsSdkFailure(ex) && IsUnknownOutcome(ex))
        {
            // Outcome unknown: the subscription may exist. Re-read by our reference.
            Subscription? found = null;
            try { found = await FindByReferenceAsync(claim.SubscriptionReference, ct); }
            catch (Exception reread) when (IsSdkFailure(reread))
            {
                _logger.LogWarning("Re-read after unknown subscribe outcome failed for user {UserKey}", claim.UserKey);
            }
            if (found is not null) return found;
            // Keep the claim (status Claimed): GET /api/my-subscriptions and the next subscribe attempt reconcile it.
            _logger.LogWarning("Subscribe outcome unknown for user {UserKey}; claim kept for reconciliation", claim.UserKey);
            throw new SubscriptionException(503,
                "The subscription outcome is not yet known. It will be reconciled; check GET /api/my-subscriptions shortly.", ex);
        }
        catch (Exception ex) when (IsSdkFailure(ex))
        {
            await ReleaseClaimAsync(claim); // Maxio definitively refused: free the claim so the user can retry
            throw;
        }
    }

    private async Task ReleaseClaimAsync(SubscriptionClaim claim)
    {
        try
        {
            _db.SubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogWarning("Subscription claim released for user {UserKey}", claim.UserKey);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release subscription claim for user {UserKey}", claim.UserKey);
        }
    }

    // ----------------------------------------------------------------- read

    public async Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string userKey, CancellationToken cancellationToken)
    {
        using var cts = Budget(ReadBudget, cancellationToken);
        var ct = cts.Token;
        try
        {
            var claim = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.UserKey == userKey, ct);
            if (claim is not null)
            {
                if (claim.Status == SubscriptionClaimStatus.Completed)
                    return new[] { await ReadAsync(claim.MaxioSubscriptionId!.Value, claim.PlanHandle, ct) };
                var reconciled = await ReconcileAsync(claim, ct);
                return reconciled is null ? Array.Empty<SubscriptionInfo>() : new[] { reconciled };
            }

            // No local row (e.g. after a restart with the in-memory store): rebuild from Maxio by user reference.
            var customerId = await TryReadCustomerAsync(userKey, ct);
            if (customerId is null) return Array.Empty<SubscriptionInfo>();
            var subs = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: ct);
            return subs.Select(s => s.Subscription).Where(s => s?.Id is not null).Select(s => Map(s!, null)).ToList();
        }
        catch (Exception ex) when (IsSdkFailure(ex))
        {
            throw Translate(ex, "reading subscriptions");
        }
    }

    private async Task<SubscriptionInfo?> ReconcileAsync(SubscriptionClaim claim, CancellationToken ct)
    {
        var sub = await FindByReferenceAsync(claim.SubscriptionReference, ct);
        if (sub?.Id is null) return null;
        claim.Complete(sub.Id.Value);
        await _db.SaveChangesAsync(ct);
        return Map(sub, claim.PlanHandle);
    }

    private async Task<SubscriptionInfo> ReadAsync(int subscriptionId, string? planHandle, CancellationToken ct)
    {
        var response = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
        var sub = response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
        return Map(sub, planHandle);
    }

    // -------------------------------------------------------------- lookups

    /// <summary>Returns the Maxio customer id, or null when Maxio says the customer does not exist (404 only).</summary>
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
    }

    // -------------------------------------------------------------- helpers

    private static SubscriptionInfo Map(Subscription sub, string? planHandle)
    {
        var cents = sub.ProductPriceInCents ?? sub.Product?.PriceInCents ?? 0;
        return new SubscriptionInfo(
            sub.Id!.Value,
            sub.Product?.Handle ?? planHandle ?? string.Empty,
            sub.Product?.Name ?? sub.Product?.Handle ?? planHandle ?? string.Empty,
            cents / 100m,
            sub.State?.Value ?? "unknown",
            sub.NextAssessmentAt);
    }

    private static MaxioAdvancedBilling.Models.Enums.CollectionMethod CollectionMethodFor(string? configured)
    {
        var value = string.IsNullOrWhiteSpace(configured) ? "remittance" : configured.Trim().ToLowerInvariant();
        return MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(value, out var known) && known is not null
            ? known
            : throw new InvalidOperationException("Maxio:PaymentCollectionMethod must be one of automatic, remittance, prepaid, invoice.");
    }

    private static (string First, string Last) SplitName(string userKey)
    {
        var local = userKey.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return (local.Length > 0 ? local : "User", "User");
        var first = Capitalize(parts[0]);
        var last = parts.Length > 1 ? Capitalize(parts[^1]) : "User";
        return (first, last);
    }

    private static string Capitalize(string s) => char.ToUpperInvariant(s[0]) + s[1..];

    private static CancellationTokenSource Budget(TimeSpan budget, CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);
        return cts;
    }

    private static bool IsSdkFailure(Exception ex) => ex is SdkException;

    /// <summary>The write may have been applied although we saw no definite answer.</summary>
    private static bool IsUnknownOutcome(Exception ex) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        ResponseDeserializationException r => (int)r.StatusCode is >= 200 and < 300 || (int)r.StatusCode >= 500,
        ApiException a => (int)a.StatusCode >= 500,
        _ => false
    };

    /// <summary>Convert an SDK failure into a caller-safe exception with a distinct status.</summary>
    private SubscriptionException Translate(Exception ex, string action)
    {
        if (ex is SubscriptionException already) return already;
        _logger.LogError(ex, "Maxio call failed while {Action}", action);
        return ex switch
        {
            AuthSchemeException => new SubscriptionException(502, "Billing provider is unavailable."),
            SdkTimeoutException => new SubscriptionException(504, "Billing provider did not answer in time.", ex),
            SdkConnectionException => new SubscriptionException(502, "Billing provider is unreachable.", ex),
            ApiException<CreateCustomerError> => new SubscriptionException(422, "The billing provider rejected the customer details.", ex),
            ApiException<CreateSubscriptionError> e => new SubscriptionException(422,
                "The billing provider rejected the subscription request: " + e.Error.Match(
                    onErrorListResponse1: l => string.Join("; ", l.Errors),
                    otherwise: raw => "HTTP " + (int)raw.StatusCode), ex),
            ApiException a when a.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                => new SubscriptionException(502, "Billing provider is unavailable.", ex),
            ApiException a when a.StatusCode == HttpStatusCode.TooManyRequests
                => new SubscriptionException(503, "Billing provider is busy. Please retry shortly.", ex),
            ApiException a when (int)a.StatusCode is >= 400 and < 500
                => new SubscriptionException(502, "Billing provider could not process the request.", ex),
            _ => new SubscriptionException(502, "Billing provider returned an unusable response.", ex)
        };
    }
}
