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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Subscriptions;

/// <summary>
/// Subscribe flow against Maxio (billing system of record). Every write follows
/// claim (EF primary key) -> SDK call -> record result, and an ambiguous outcome is reconciled
/// by re-reading Maxio using the deterministic references.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;
    private static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, CatalogContext db, MaxioSettings settings,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings;
        _logger = logger;
    }

    // ---------- plans ----------

    public Task<PlanListResult> ListPlansAsync(CancellationToken ct) => Bounded(ListPlansCoreAsync, ct);

    private async Task<PlanListResult> ListPlansCoreAsync(CancellationToken ct)
    {
        var plans = new List<PlanInfo>();
        var complete = false;
        try
        {
            for (var page = 1; page <= MaxPlanPages; page++)
            {
                var products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlanPageSize,
                        IncludeArchived = false
                    }, cancellationToken: ct);

                foreach (var wrapper in products)
                {
                    var p = wrapper.Product;
                    if (string.IsNullOrEmpty(p.Handle) || p.ArchivedAt != null) continue;
                    plans.Add(new PlanInfo(
                        p.Handle,
                        p.Name ?? p.Handle,
                        p.Description,
                        (p.PriceInCents ?? 0) / 100m,
                        p.Interval,
                        p.IntervalUnit?.Value));
                }

                if (products.Count < PlanPageSize) { complete = true; break; }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex, "listing plans");
        }
        return new PlanListResult(plans, complete);
    }

    // ---------- subscribe ----------

    public Task<SubscribeResult> SubscribeAsync(SubscriberIdentity user, string? planHandle, CancellationToken ct)
        => Bounded(c => SubscribeCoreAsync(user, planHandle, c), ct);

    private async Task<SubscribeResult> SubscribeCoreAsync(SubscriberIdentity user, string? planHandle, CancellationToken ct)
    {
        var handle = string.IsNullOrWhiteSpace(planHandle) ? _settings.DefaultPlanHandle : planHandle.Trim();
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(SubscriptionFailure.InvalidPlan,
                "planHandle is required (no default plan is configured).");

        // Cross-operation invariant: the handle must be one the plan list offers for the configured family.
        var offered = await ListPlansCoreAsync(ct);
        if (!offered.Plans.Any(p => p.Handle == handle))
        {
            throw offered.IsComplete
                ? new SubscriptionException(SubscriptionFailure.InvalidPlan, $"Unknown plan '{handle}'.")
                : new SubscriptionException(SubscriptionFailure.CatalogUnavailable,
                    "The plan catalog could not be fully read; try again later.");
        }

        var customerId = await EnsureCustomerAsync(user, ct);
        return await EnsureSubscriptionAsync(user, handle, customerId, ct);
    }

    /// <summary>Plans need no card on file, so the subscription is collected by invoice/remittance unless configured otherwise.</summary>
    private static CollectionMethod? CollectionMethodFor(MaxioSettings settings) =>
        CollectionMethod.TryGetKnownValue(
            (settings.PaymentCollectionMethod ?? MaxioSettings.DefaultPaymentCollectionMethod).ToLowerInvariant(), out var m) ? m : null;

    private static string CustomerReference(string userKey) => "eshop-user-" + userKey.ToLowerInvariant();

    private string SubscriptionReference(string userKey) =>
        "eshop-sub-" + userKey.ToLowerInvariant() + "-" + _settings.ProductFamilyHandle;

    // ----- customer -----

    private async Task<int> EnsureCustomerAsync(SubscriberIdentity user, CancellationToken ct)
    {
        var reference = CustomerReference(user.UserKey);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var link = new MaxioCustomerLink
            {
                UserKey = user.UserKey,
                Reference = reference,
                Status = LinkStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow
            };

            // 1. claim (primary key refuses the second caller)
            try
            {
                _db.MaxioCustomerLinks.Add(link);
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _db.Entry(link).State = EntityState.Detached;
                var existing = await _db.MaxioCustomerLinks.AsNoTracking()
                    .FirstOrDefaultAsync(l => l.UserKey == user.UserKey, ct);
                if (existing is null) throw; // not a key conflict
                if (existing.Status == LinkStatus.Ready && existing.MaxioCustomerId is int readyId) return readyId;

                // Pending: either in flight on another request or an unsettled earlier outcome.
                var found = await TryReadCustomerAsync(reference, ct);
                if (found is int foundId)
                {
                    await MarkCustomerReadyAsync(user.UserKey, foundId, ct);
                    return foundId;
                }
                if (existing.CreatedAt < DateTimeOffset.UtcNow - StaleClaimAge && attempt == 0)
                {
                    // Abandoned claim and Maxio has no such customer: release it and claim again.
                    await DeleteRowsAsync(_db.MaxioCustomerLinks.Where(l => l.UserKey == user.UserKey), ct);
                    continue;
                }
                throw new DuplicateSubscribeException("A subscription request for this user is already in progress.");
            }

            // 2. SDK: reuse by reference (restart/lost claim), else create
            try
            {
                var existingId = await TryReadCustomerAsync(reference, ct);
                if (existingId is int id0)
                {
                    await MarkCustomerReadyAsync(user.UserKey, id0, ct);
                    return id0;
                }

                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = user.FirstName,
                            LastName = user.LastName,
                            Email = user.Email,
                            Reference = reference
                        }
                    }
                }, cancellationToken: ct);

                var newId = created.Customer.Id
                    ?? throw new SubscriptionException(SubscriptionFailure.OutcomeUnknown, "Maxio returned a customer without an id.");
                // 3. record
                await MarkCustomerReadyAsync(user.UserKey, newId, ct);
                return newId;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
            {
                if (IsAmbiguous(ex))
                {
                    // Outcome unknown: settle by re-reading with the reference we sent.
                    var settled = await TryReadCustomerSafeAsync(reference);
                    if (settled is int sid)
                    {
                        await MarkCustomerReadyAsync(user.UserKey, sid, CancellationToken.None);
                        return sid;
                    }
                    _logger.LogWarning(ex, "CreateCustomer outcome unknown for {Reference}; claim left Pending", reference);
                    throw new SubscriptionException(SubscriptionFailure.OutcomeUnknown,
                        "The customer could not be confirmed with the billing system yet; retry shortly.", ex);
                }
                // Definite failure: release the claim.
                await ReleaseCustomerClaimAsync(user.UserKey);
                throw Translate(ex, "creating the customer");
            }
        }
        throw new DuplicateSubscribeException("A subscription request for this user is already in progress.");
    }

    private async Task MarkCustomerReadyAsync(string userKey, int customerId, CancellationToken ct)
    {
        var row = await _db.MaxioCustomerLinks.FirstAsync(l => l.UserKey == userKey, ct);
        row.MaxioCustomerId = customerId;
        row.Status = LinkStatus.Ready;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseCustomerClaimAsync(string userKey)
    {
        var row = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.UserKey == userKey);
        if (row is { Status: LinkStatus.Pending })
        {
            _db.MaxioCustomerLinks.Remove(row);
            await _db.SaveChangesAsync();
        }
    }

    private async Task<int?> TryReadCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // a genuine miss; any other failure (incl. unreadable body) propagates
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex, "looking up the customer");
        }
    }

    private async Task<int?> TryReadCustomerSafeAsync(string reference)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { return await TryReadCustomerAsync(reference, cts.Token); }
        catch (Exception) { return null; }
    }

    // ----- subscription -----

    private async Task<SubscribeResult> EnsureSubscriptionAsync(SubscriberIdentity user, string handle, int customerId, CancellationToken ct)
    {
        var reference = SubscriptionReference(user.UserKey);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new MaxioSubscriptionClaim
            {
                UserKey = user.UserKey,
                PlanHandle = handle,
                Reference = reference,
                Status = LinkStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow
            };

            // 1. claim
            try
            {
                _db.MaxioSubscriptionClaims.Add(claim);
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                var existing = await _db.MaxioSubscriptionClaims.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.UserKey == user.UserKey, ct);
                if (existing is null) throw;

                if (existing.PlanHandle != handle)
                    throw new DuplicateSubscribeException($"You already have a subscription to '{existing.PlanHandle}'.");

                if (existing.Status == LinkStatus.Ready && existing.MaxioSubscriptionId is int sid)
                    return new SubscribeResult(await ReadAsync(sid, ct), true);

                // Pending: settle from Maxio.
                var found = await FindExistingAsync(customerId, reference, handle, ct);
                if (found is not null)
                {
                    await MarkSubscriptionActiveAsync(user.UserKey, found.SubscriptionId, ct);
                    return new SubscribeResult(found, true);
                }
                if (existing.CreatedAt < DateTimeOffset.UtcNow - StaleClaimAge && attempt == 0)
                {
                    await DeleteRowsAsync(_db.MaxioSubscriptionClaims.Where(c => c.UserKey == user.UserKey), ct);
                    continue;
                }
                throw new DuplicateSubscribeException("A subscription request for this user is already in progress.");
            }

            // 2. SDK
            try
            {
                var already = await FindExistingAsync(customerId, reference, handle, ct);
                if (already is not null)
                {
                    await MarkSubscriptionActiveAsync(user.UserKey, already.SubscriptionId, ct);
                    return new SubscribeResult(already, true);
                }

                var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = CollectionMethodFor(_settings)
                        }
                    }
                }, cancellationToken: ct);

                var sub = response.Subscription;
                var subId = sub.Id
                    ?? throw new SubscriptionException(SubscriptionFailure.OutcomeUnknown, "Maxio returned a subscription without an id.");
                // 3. record
                await MarkSubscriptionActiveAsync(user.UserKey, subId, ct);
                _logger.LogInformation("Subscribed user to plan {Plan}: subscription {SubscriptionId}, state {State}",
                    handle, subId, sub.State?.Value);
                return new SubscribeResult(Project(sub), false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
            {
                if (IsAmbiguous(ex))
                {
                    var settled = await FindExistingSafeAsync(customerId, reference, handle);
                    if (settled is not null)
                    {
                        await MarkSubscriptionActiveAsync(user.UserKey, settled.SubscriptionId, CancellationToken.None);
                        return new SubscribeResult(settled, false);
                    }
                    _logger.LogWarning(ex, "CreateSubscription outcome unknown for {Reference}; claim left Pending", reference);
                    throw new SubscriptionException(SubscriptionFailure.OutcomeUnknown,
                        "The subscription could not be confirmed with the billing system yet; retry shortly.", ex);
                }
                await ReleaseSubscriptionClaimAsync(user.UserKey);
                throw Translate(ex, "creating the subscription");
            }
        }
        throw new DuplicateSubscribeException("A subscription request for this user is already in progress.");
    }

    private async Task MarkSubscriptionActiveAsync(string userKey, int subscriptionId, CancellationToken ct)
    {
        var row = await _db.MaxioSubscriptionClaims.FirstAsync(c => c.UserKey == userKey, ct);
        row.MaxioSubscriptionId = subscriptionId;
        row.Status = LinkStatus.Ready;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseSubscriptionClaimAsync(string userKey)
    {
        var row = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(c => c.UserKey == userKey);
        if (row is { Status: LinkStatus.Pending })
        {
            _db.MaxioSubscriptionClaims.Remove(row);
            await _db.SaveChangesAsync();
        }
    }

    private async Task<SubscriptionInfo?> FindExistingAsync(int customerId, string reference, string handle, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            if (r.Subscription.Id is not null) return Project(r.Subscription);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // not found by reference: fall through to the customer listing
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex, "looking up the subscription");
        }

        try
        {
            var list = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
            var match = list.Select(s => s.Subscription).FirstOrDefault(s =>
                s.Product?.Handle == handle &&
                s.State?.Value is not ("canceled" or "expired" or "failed_to_create"));
            return match?.Id is null ? null : Project(match);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex, "listing the customer's subscriptions");
        }
    }

    private async Task<SubscriptionInfo?> FindExistingSafeAsync(int customerId, string reference, string handle)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { return await FindExistingAsync(customerId, reference, handle, cts.Token); }
        catch (Exception) { return null; }
    }

    // ---------- my subscriptions ----------

    public Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(string userKey, CancellationToken ct)
        => Bounded(c => ListSubscriptionsCoreAsync(userKey, c), ct);

    private async Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsCoreAsync(string userKey, CancellationToken ct)
    {
        var claims = await _db.MaxioSubscriptionClaims.AsNoTracking()
            .Where(c => c.UserKey == userKey && c.Status == LinkStatus.Ready && c.MaxioSubscriptionId != null)
            .ToListAsync(ct);

        var result = new List<SubscriptionInfo>();
        foreach (var c in claims)
            result.Add(await ReadAsync(c.MaxioSubscriptionId!.Value, ct));
        if (result.Count > 0) return result;

        // No local record (e.g. in-memory store was reset): recover from Maxio via the customer reference.
        var customerId = await TryReadCustomerAsync(CustomerReference(userKey), ct);
        if (customerId is null) return result;
        var plans = await ListPlansCoreAsync(ct);
        var handles = plans.Plans.Select(p => p.Handle).ToHashSet();
        try
        {
            var list = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: ct);
            result.AddRange(list.Select(s => s.Subscription)
                .Where(s => s.Id is not null && s.Product?.Handle is { } h && handles.Contains(h))
                .Select(Project));
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex, "listing subscriptions");
        }
        return result;
    }

    private async Task<SubscriptionInfo> ReadAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            return Project(r.Subscription);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex, "reading the subscription");
        }
    }

    // ---------- helpers ----------

    private async Task DeleteRowsAsync<T>(IQueryable<T> query, CancellationToken ct) where T : class
    {
        var rows = await query.ToListAsync(ct);
        _db.RemoveRange(rows);
        await _db.SaveChangesAsync(ct);
    }

    private static SubscriptionInfo Project(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents is long c ? c / 100m : null,
        s.State?.Value,
        s.NextAssessmentAt,
        s.Customer?.Id);

    private static bool IsAmbiguous(Exception ex) =>
        ex is SdkConnectionException // includes SdkTimeoutException
        || (ex is ResponseDeserializationException rde && (int)rde.StatusCode is >= 200 and < 300);

    private SubscriptionException Translate(Exception ex, string action)
    {
        switch (ex)
        {
            case ApiException<CreateCustomerError> e:
                _logger.LogWarning("Maxio rejected {Action}: HTTP {Status}", action, (int)e.StatusCode);
                return new SubscriptionException(SubscriptionFailure.ProviderRejected,
                    $"The billing system rejected {action}: {DescribeCustomerError(e)}", ex);
            case ApiException<CreateSubscriptionError> e:
                _logger.LogWarning("Maxio rejected {Action}: HTTP {Status}", action, (int)e.StatusCode);
                return new SubscriptionException(SubscriptionFailure.ProviderRejected,
                    $"The billing system rejected {action}: {DescribeSubscriptionError(e)}", ex);
            case ApiException api:
                // Other statuses (401/403/429/5xx/404 on reads) are our credentials, quota or the provider: not the caller's fault.
                _logger.LogWarning("Maxio call failed while {Action}: HTTP {Status}", action, (int)api.StatusCode);
                return new SubscriptionException(SubscriptionFailure.ProviderUnavailable,
                    "The billing system is unavailable.", ex);
            default:
                _logger.LogError(ex, "Maxio call failed while {Action}", action);
                return new SubscriptionException(SubscriptionFailure.ProviderUnavailable,
                    "The billing system is unavailable.", ex);
        }
    }

    private static string DescribeCustomerError(ApiException<CreateCustomerError> e) =>
        e.Error.TryGetCustomerErrorResponse1(out var body) && body is not null
            ? Truncate(System.Text.Json.JsonSerializer.Serialize(body))
            : e.Error.TryGetRawError(out var raw) ? Truncate(raw.ReadAsString()) : "validation failed.";

    private static string DescribeSubscriptionError(ApiException<CreateSubscriptionError> e) =>
        e.Error.TryGetErrorListResponse1(out var body) && body is not null
            ? Truncate(System.Text.Json.JsonSerializer.Serialize(body))
            : e.Error.TryGetRawError(out var raw) ? Truncate(raw.ReadAsString()) : "validation failed.";

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(OperationBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SubscriptionException(SubscriptionFailure.OutcomeUnknown,
                "The operation timed out; its outcome is not yet confirmed. Retry shortly.");
        }
    }
}

/// <summary>Raised when a concurrent or conflicting subscribe request already holds the claim (HTTP 409).</summary>
public class DuplicateSubscribeException : SubscriptionException
{
    public DuplicateSubscribeException(string message) : base(SubscriptionFailure.Conflict, message) { }
}
