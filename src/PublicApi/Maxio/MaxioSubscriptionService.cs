using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface IMaxioSubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListForUserAsync(string userName, CancellationToken ct);
}

/// <summary>
/// The single integration boundary to Maxio. Every write follows: claim (own store) -> SDK call -> record result.
/// </summary>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int PlanPageSize = 200;
    private const int PlanMaxPages = 10;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClaimStaleAfter = TimeSpan.FromMinutes(2);
    // Writes are never resent by the SDK: at most one send reaches Maxio, failures are reconciled instead.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, AppIdentityDbContext db, UserManager<ApplicationUser> userManager,
        IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _userManager = userManager;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Bounded(t => ReadAsync(() => LoadPlansAsync(t)), ct);

    private async Task<PlanList> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > PlanMaxPages) { truncated = true; break; }
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                }, cancellationToken: ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p.ArchivedAt != null || string.IsNullOrEmpty(p.Handle)) continue;
                plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name ?? p.Handle,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                    RequiresPaymentMethod = p.RequireCreditCard == true,
                });
            }
            if (batch.Count < PlanPageSize) break;
        }
        _logger.LogInformation("Maxio plans listed: {Count} (truncated: {Truncated})", plans.Count, truncated);
        return new PlanList { Plans = plans, Truncated = truncated };
    }

    // ------------------------------------------------------------ subscribe

    public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Bounded(async t => await SubscribeCoreAsync(await ResolveUserAsync(userName), planHandle, t), ct);

    /// <summary>Identity comes from the JWT (username); the eShop user id is the Maxio customer reference.</summary>
    private async Task<ApplicationUser> ResolveUserAsync(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(SubscriptionFailure.Unauthorized, "Unknown user.");
    }

    private async Task<SubscribeResult> SubscribeCoreAsync(ApplicationUser user, string planHandle, CancellationToken ct)
    {
        // Invariant: the plan must be one this application offers (the plans list), checked before any claim or write.
        var offered = await ReadAsync(() => LoadPlansAsync(ct));
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (offered.Truncated)
                throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "The plan list could not be fully loaded; try again later.");
            throw new SubscriptionException(SubscriptionFailure.PlanNotOffered, $"Plan '{planHandle}' is not available.");
        }
        if (plan.RequiresPaymentMethod)
            throw new SubscriptionException(SubscriptionFailure.Unprocessable, "This plan requires a payment method, which is not supported yet.");

        var customerId = await EnsureCustomerAsync(user, ct);

        var key = MaxioClaim.SubscriptionKey(plan.Handle);
        var reference = $"{user.Id}:{plan.Handle}";

        var claim = await AcquireClaimAsync(user.Id, key, ct);
        if (!claim.Acquired)
        {
            // Another request (or an earlier one) owns this subscription: never send a second create.
            var existing = await ReadAsync(() => FindByReferenceAsync(reference, ct));
            if (existing?.Id != null)
            {
                if (claim.Existing!.Status != MaxioClaim.StatusCompleted)
                    await SetClaimAsync(user.Id, key, MaxioClaim.StatusCompleted, existing.Id);
                return new SubscribeResult(ToDto(existing), true);
            }
            _logger.LogWarning("Duplicate subscribe refused for user {UserId} plan {Plan}; claim status {Status}", user.Id, plan.Handle, claim.Existing!.Status);
            throw new SubscriptionException(SubscriptionFailure.InProgress, "A subscription request for this plan is already in progress.");
        }

        Subscription? created = null;
        var id = await RunClaimedWriteAsync(user.Id, key, "CreateSubscription",
            write: async t =>
            {
                var resp = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            Reference = reference,
                            // No card is captured: the plans do not require a payment method, so the subscription is
                            // billed by invoice (the customer pays invoices themselves).
                            PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                        }
                    }
                }, NoRetry, t);
                created = resp.Subscription ?? throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "Unexpected response from subscription provider.");
                return created.Id ?? throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "Unexpected response from subscription provider.");
            },
            reconcile: async t =>
            {
                created = await FindByReferenceAsync(reference, t);
                return created?.Id;
            },
            ct);

        created ??= await ReadAsync(() => FindByReferenceAsync(reference, ct));
        if (created is null)
            throw new SubscriptionException(SubscriptionFailure.Pending, "Your subscription was created; its details are not available yet.");
        _logger.LogInformation("Maxio subscription {SubscriptionId} created for user {UserId}, plan {Plan}, state {State}",
            id, user.Id, plan.Handle, created.State?.Value);
        return new SubscribeResult(ToDto(created), false);
    }

    // ------------------------------------------------------------- customer

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var done = await GetClaimAsync(user.Id, MaxioClaim.CustomerKey);
        if (done is { Status: MaxioClaim.StatusCompleted, MaxioId: not null })
            return done.MaxioId.Value;

        var existing = await ReadAsync(() => LookupCustomerAsync(user.Id, ct));
        if (existing is not null)
        {
            await SetClaimAsync(user.Id, MaxioClaim.CustomerKey, MaxioClaim.StatusCompleted, existing);
            return existing.Value;
        }

        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email) && user.UserName?.Contains('@') == true) email = user.UserName;
        if (string.IsNullOrWhiteSpace(email))
            throw new SubscriptionException(SubscriptionFailure.Unprocessable, "Your account has no email address, which is required to subscribe.");
        var at = email.IndexOf('@');
        var local = at > 0 ? email.Substring(0, at) : email;

        var claim = await AcquireClaimAsync(user.Id, MaxioClaim.CustomerKey, ct);
        if (!claim.Acquired)
        {
            // Lost the race (or an earlier attempt is unsettled): wait briefly for Maxio to show the customer; never create.
            for (var attempt = 0; attempt < 5; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
                var found = await ReadAsync(() => LookupCustomerAsync(user.Id, ct));
                if (found is not null)
                {
                    await SetClaimAsync(user.Id, MaxioClaim.CustomerKey, MaxioClaim.StatusCompleted, found);
                    return found.Value;
                }
            }
            throw new SubscriptionException(SubscriptionFailure.InProgress, "Your account is being set up for billing; try again shortly.");
        }

        return await RunClaimedWriteAsync(user.Id, MaxioClaim.CustomerKey, "CreateCustomer",
            write: async t =>
            {
                var resp = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = "eShopOnWeb user",
                            Email = email,
                            Reference = user.Id,
                        }
                    }
                }, NoRetry, t);
                var cid = resp.Customer.Id ?? throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "Unexpected response from subscription provider.");
                _logger.LogInformation("Maxio customer {CustomerId} created for user {UserId}", cid, user.Id);
                return cid;
            },
            reconcile: t => LookupCustomerAsync(user.Id, t),
            ct);
    }

    /// <summary>Returns null only on a definite 404 from Maxio; any other failure throws.</summary>
    private async Task<int?> LookupCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return resp.Customer.Id;
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException && ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return resp.Subscription;
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException && ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // -------------------------------------------------------- my subscriptions

    public Task<IReadOnlyList<SubscriptionDto>> ListForUserAsync(string userName, CancellationToken ct) =>
        Bounded<IReadOnlyList<SubscriptionDto>>(t => ReadAsync<IReadOnlyList<SubscriptionDto>>(async () =>
        {
            var user = await ResolveUserAsync(userName);
            var customerId = await LookupCustomerAsync(user.Id, t);
            if (customerId is null) return Array.Empty<SubscriptionDto>();
            var subs = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: t);
            return subs
                .Select(s => s.Subscription)
                .Where(s => s?.Product?.ProductFamily?.Handle == _settings.ProductFamilyHandle)
                .Select(s => ToDto(s!))
                .ToList();
        }), ct);

    // ------------------------------------------------------- write machinery

    /// <summary>
    /// Runs one Maxio write whose claim is already held. Success completes the claim; a definite refusal
    /// releases it; an unknown outcome is reconciled by re-reading Maxio, else the claim is left Unknown.
    /// </summary>
    private async Task<int> RunClaimedWriteAsync(string userId, string key, string operation,
        Func<CancellationToken, Task<int>> write, Func<CancellationToken, Task<int?>> reconcile, CancellationToken ct)
    {
        try
        {
            var id = await write(ct);
            await SetClaimAsync(userId, key, MaxioClaim.StatusCompleted, id);
            return id;
        }
        catch (SubscriptionException)
        {
            await ReleaseClaimAsync(userId, key);
            throw;
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            LogMaxioFailure(ex, operation, userId);
            int? found = null;
            try { found = await reconcile(ct); }
            catch (Exception re) when (re is not OperationCanceledException)
            { _logger.LogWarning(re, "Maxio reconcile after {Operation} failed for user {UserId}", operation, userId); }
            if (found is not null)
            {
                await SetClaimAsync(userId, key, MaxioClaim.StatusCompleted, found);
                return found.Value;
            }
            await SetClaimAsync(userId, key, MaxioClaim.StatusUnknown, null);
            throw new SubscriptionException(SubscriptionFailure.Pending,
                "We could not confirm the result with the billing provider yet. Retrying later is safe; no duplicate will be created.", ex);
        }
        catch (OperationCanceledException)
        {
            await SetClaimAsync(userId, key, MaxioClaim.StatusUnknown, null);
            throw;
        }
        catch (ApiException ex)
        {
            LogMaxioFailure(ex, operation, userId);
            await ReleaseClaimAsync(userId, key);
            throw MapWriteRefusal(ex);
        }
        catch (SdkException ex)
        {
            LogMaxioFailure(ex, operation, userId);
            await ReleaseClaimAsync(userId, key);
            throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "The billing provider is unavailable.", ex);
        }
    }

    // A transport failure, a 5xx, or an unreadable 2xx means Maxio may already have acted.
    private static bool IsUnknownOutcome(Exception ex) => ex switch
    {
        SdkConnectionException => true,
        ResponseDeserializationException r => (int)r.StatusCode is >= 200 and < 300 || (int)r.StatusCode >= 500,
        ApiException a => (int)a.StatusCode >= 500,
        _ => false,
    };

    private static SubscriptionException MapWriteRefusal(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        if (status is 401 or 403 or 429)
            return new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "The billing provider is unavailable.", ex);
        string? detail = null;
        if (ex is ApiException<CreateSubscriptionError> cs && cs.Error.TryGetErrorListResponse1(out var list) && list is not null)
            detail = string.Join("; ", list.Errors);
        return new SubscriptionException(SubscriptionFailure.Unprocessable,
            detail is { Length: > 0 } ? detail : "The billing provider rejected the request.", ex);
    }

    private void LogMaxioFailure(Exception ex, string operation, string userId)
    {
        string? requestId = null;
        if (ex is ApiException api)
            foreach (var h in api.Headers)
                if (h.Key.Contains("request-id", StringComparison.OrdinalIgnoreCase)) requestId = string.Join(",", h.Value);
        _logger.LogError(ex, "Maxio {Operation} failed for user {UserId}: {Type} status {Status} requestId {RequestId}",
            operation, userId, ex.GetType().Name, (ex as ApiException)?.StatusCode, requestId);
    }

    // ----------------------------------------------------------- read helper

    private async Task<T> ReadAsync<T>(Func<Task<T>> read)
    {
        try { return await read(); }
        catch (SubscriptionException) { throw; }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio read timed out");
            throw new SubscriptionException(SubscriptionFailure.ProviderTimeout, "The billing provider did not answer in time.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio read failed: {Type} status {Status}", ex.GetType().Name, (ex as ApiException)?.StatusCode);
            throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "The billing provider is unavailable.", ex);
        }
    }

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> body, CancellationToken caller)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(CallBudget);
        try { return await body(cts.Token); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            throw new SubscriptionException(SubscriptionFailure.ProviderTimeout, "The billing provider did not answer in time.");
        }
    }

    // ---------------------------------------------------------------- claims

    private record ClaimOutcome(bool Acquired, MaxioClaim? Existing);

    /// <summary>Insert-or-refuse on the (UserId, ClaimKey) primary key; a stale unsettled claim is taken over.</summary>
    private async Task<ClaimOutcome> AcquireClaimAsync(string userId, string key, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (await TryInsertClaimAsync(userId, key)) return new ClaimOutcome(true, null);
            var existing = await GetClaimAsync(userId, key);
            if (existing is null) continue; // released between our insert and read: try again
            var stale = existing.Status != MaxioClaim.StatusCompleted && DateTime.UtcNow - existing.ClaimedAtUtc > ClaimStaleAfter;
            if (!stale) return new ClaimOutcome(false, existing);
            _logger.LogWarning("Taking over stale Maxio claim {Key} for user {UserId} (status {Status})", key, userId, existing.Status);
            await ReleaseClaimAsync(userId, key);
        }
        var current = await GetClaimAsync(userId, key);
        return new ClaimOutcome(false, current ?? new MaxioClaim { UserId = userId, ClaimKey = key });
    }

    private async Task<bool> TryInsertClaimAsync(string userId, string key)
    {
        var claim = new MaxioClaim { UserId = userId, ClaimKey = key, Status = MaxioClaim.StatusPending, ClaimedAtUtc = DateTime.UtcNow };
        try
        {
            _db.MaxioClaims.Add(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // The store refused the second claim for this key.
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private Task<MaxioClaim?> GetClaimAsync(string userId, string key) =>
        _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId && c.ClaimKey == key);

    private async Task SetClaimAsync(string userId, string key, string status, int? maxioId)
    {
        var claim = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.UserId == userId && c.ClaimKey == key);
        if (claim is null)
        {
            claim = new MaxioClaim { UserId = userId, ClaimKey = key };
            _db.MaxioClaims.Add(claim);
        }
        claim.Status = status;
        if (maxioId is not null) claim.MaxioId = maxioId;
        claim.ClaimedAtUtc = claim.Status == MaxioClaim.StatusCompleted ? claim.ClaimedAtUtc : DateTime.UtcNow;
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException ex)
        {
            _db.Entry(claim).State = EntityState.Detached;
            _logger.LogWarning(ex, "Could not record Maxio claim state {Status} for {Key}", status, key);
        }
    }

    private async Task ReleaseClaimAsync(string userId, string key)
    {
        var claim = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.UserId == userId && c.ClaimKey == key);
        if (claim is null) return;
        _db.MaxioClaims.Remove(claim);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException ex)
        {
            _db.Entry(claim).State = EntityState.Detached;
            _logger.LogWarning(ex, "Could not release Maxio claim {Key}", key);
        }
    }

    // --------------------------------------------------------------- mapping

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CreatedAt = s.CreatedAt,
    };
}
