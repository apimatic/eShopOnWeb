using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using M = MaxioAdvancedBilling.Models;
using R = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The only place that talks to Maxio. Every SDK failure leaves here as a <see cref="BillingException"/>
/// carrying a status and a reason the caller can read.
/// </summary>
public class BillingService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 25;
    private const int MaxUsagePages = 50;
    private const int MaxInvoicePages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan SiteCacheTtl = TimeSpan.FromMinutes(5);

    // Reads may be resent by the SDK; writes never are (a resent charge or state change could happen twice).
    private static readonly RequestOptions ReadOptions = new() { Timeout = TimeSpan.FromSeconds(10), MaxRetries = 2 };
    private static readonly RequestOptions WriteOptions = new() { Timeout = TimeSpan.FromSeconds(30), MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IMemoryCache _cache;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly WriteClaimStore _claims;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, IMemoryCache cache,
        IReadRepository<CatalogBrand> brands, WriteClaimStore claims, ILogger<BillingService> logger)
    {
        _client = client;
        _cache = cache;
        _brands = brands;
        _claims = claims;
        _logger = logger;
    }

    // ------------------------------------------------------------------ budget & error translation

    /// <summary>Runs one endpoint's work under a 90 s total budget linked to the caller's cancellation.</summary>
    public async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.", outcomeUnknown: true);
        }
    }

    private static BillingException FromStatus(HttpStatusCode status, string? detail, Exception inner)
    {
        var code = (int)status;
        var suffix = string.IsNullOrWhiteSpace(detail) ? "" : ": " + detail!.Trim();
        return code switch
        {
            404 => new BillingException(404, "The billing system has no such record" + suffix, inner: inner),
            401 or 403 => new BillingException(500, "The billing system rejected the application's credentials.", inner: inner),
            429 => new BillingException(429, "The billing system is rate limiting requests; try again shortly.", inner: inner),
            >= 400 and < 500 => new BillingException(422, "The billing system refused the request" + suffix, inner: inner),
            _ => new BillingException(502, $"The billing system failed (HTTP {code}).", outcomeUnknown: true, inner: inner),
        };
    }

    private BillingException FromOther(Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                var ok = (int)rde.StatusCode is >= 200 and < 300;
                _logger.LogError(ex, "Maxio returned an unreadable body (HTTP {Status})", (int)rde.StatusCode);
                return ok
                    ? new BillingException(502, "The billing system answered but the answer could not be read.", outcomeUnknown: true, inner: ex)
                    : FromStatus(rde.StatusCode, null, ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new BillingException(504, "The billing system did not answer in time.", outcomeUnknown: true, inner: ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio call could not complete");
                return new BillingException(502, "The billing system could not be reached.", outcomeUnknown: true, inner: ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are not usable");
                return new BillingException(500, "The billing system credentials are not usable.", inner: ex);
            case ApiException api:
                _logger.LogError(ex, "Maxio call failed (HTTP {Status})", (int)api.StatusCode);
                return FromStatus(api.StatusCode, null, ex);
            default:
                throw ex is SdkException ? new BillingException(502, "The billing system call failed.", true, ex) : ex;
        }
    }

    /// <summary>Case B operations: the error is a RawError.</summary>
    private async Task<T> CallRaw<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio refused a call: HTTP {Status} {Body}", (int)ex.StatusCode, Truncate(SafeBody(ex.Error)));
            throw FromStatus(ex.StatusCode, SafeBody(ex.Error), ex);
        }
        catch (SdkException ex) { throw FromOther(ex); }
    }

    /// <summary>Case A operations: the error is the operation's typed error; <paramref name="reason"/> reads it.</summary>
    private async Task<T> CallTyped<T, TError>(Func<Task<T>> call, Func<TError, string?> reason) where TError : ApiError
    {
        try { return await call(); }
        catch (ApiException<TError> ex)
        {
            string? detail = null;
            try { detail = reason(ex.Error); } catch (Exception) { /* detail is best effort */ }
            if (string.IsNullOrWhiteSpace(detail) && ex.Error.TryGetRawError(out var raw))
                detail = SafeBody(raw);
            _logger.LogWarning("Maxio refused a call: HTTP {Status} {Detail}", (int)ex.StatusCode, Truncate(detail));
            throw FromStatus(ex.StatusCode, detail, ex);
        }
        catch (SdkException ex) { throw FromOther(ex); }
    }

    private static string? SafeBody(RawError raw)
    {
        try { return raw.ReadAsString(); } catch (Exception) { return null; }
    }

    private static string? Truncate(string? s) => s is { Length: > 300 } ? s[..300] : s;

    private static string? ListReason(M.ErrorListResponse1? l) =>
        l?.Errors is { Count: > 0 } e ? string.Join("; ", e) : null;

    /// <summary>
    /// claim -> SDK call -> release. When the call fails with an unknown outcome the write may still have
    /// landed: <paramref name="settle"/> re-reads Maxio and returns the result when it did, null when it did not.
    /// The claim is kept (until it expires) when even the re-read fails.
    /// </summary>
    private async Task<T> WriteAsync<T>(string? claimKey, Func<CancellationToken, Task<T>> call,
        Func<CancellationToken, Task<T?>> settle, CancellationToken ct) where T : class
    {
        if (claimKey != null) await _claims.ClaimAsync(claimKey, ct);
        var release = true;
        try
        {
            return await call(ct);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            _logger.LogWarning("Outcome of write {Claim} unknown; re-reading Maxio", claimKey);
            T? settled;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                settled = await settle(cts.Token);
            }
            catch (Exception)
            {
                release = false; // keep the claim so a blind retry cannot duplicate the write
                throw new BillingException(504, "The billing system did not confirm whether the change was applied; check before retrying.", true, ex);
            }
            if (settled != null) return settled;
            throw new BillingException(ex.StatusCode, ex.Message + " The change was not applied.", false, ex);
        }
        finally
        {
            if (claimKey != null && release) await _claims.ReleaseAsync(claimKey);
        }
    }

    /// <summary>Runs a read that answers 404 with null instead of throwing.</summary>
    private static async Task<T?> OrNull<T>(Func<Task<T>> read) where T : class
    {
        try { return await read(); }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    // ------------------------------------------------------------------ site & plans

    private async Task<M.Site> GetSiteAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("maxio:site", out M.Site? cached) && cached != null)
            return cached;
        var site = (await CallRaw(() => _client.Sites.ReadSite(ReadOptions, ct))).Site
                   ?? throw new BillingException(502, "The billing system returned no site information.");
        _cache.Set("maxio:site", site, SiteCacheTtl);
        return site;
    }

    private async Task<HashSet<string>> BrandNamesAsync(CancellationToken ct)
    {
        var all = await _brands.ListAsync(ct);
        return new HashSet<string>(all.Select(b => b.Brand), StringComparer.OrdinalIgnoreCase);
    }

    private sealed record OfferedPlan(M.Product Product, string Brand);

    /// <summary>The plans this shop offers: un-archived, no card needed, in a family named like a catalog brand.</summary>
    private async Task<(List<OfferedPlan> Plans, bool Truncated)> OfferedPlansAsync(CancellationToken ct)
    {
        var brands = await BrandNamesAsync(ct);
        var result = new List<OfferedPlan>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var batch = await CallRaw(() => _client.Products.ListProducts(
                new R.Products.ListProductsRequest { Page = page, PerPage = PlanPageSize }, ReadOptions, ct));
            foreach (var p in batch.Select(b => b.Product))
            {
                if (p?.Id == null || string.IsNullOrEmpty(p.Handle)) continue;
                if (p.ArchivedAt != null || p.RequireCreditCard == true) continue;
                var family = p.ProductFamily?.Name;
                if (family == null || !brands.Contains(family)) continue;
                result.Add(new OfferedPlan(p, family));
            }
            if (batch.Count < PlanPageSize) break;
            if (page >= MaxPlanPages) { truncated = true; break; }
        }
        return (result, truncated);
    }

    private PlanDto ToPlanDto(OfferedPlan o, string? currency) => new()
    {
        Id = o.Product.Id!.Value,
        Handle = o.Product.Handle!,
        Name = o.Product.Name ?? o.Product.Handle!,
        Brand = o.Brand,
        Price = (o.Product.PriceInCents ?? 0) / 100m,
        Currency = currency,
        Interval = o.Product.Interval,
        IntervalUnit = o.Product.IntervalUnit?.Value,
    };

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var site = await GetSiteAsync(ct);
        var (plans, truncated) = await OfferedPlansAsync(ct);
        return new ListPlansResponse { Plans = plans.Select(p => ToPlanDto(p, site.Currency)).ToList(), Truncated = truncated };
    }

    private async Task<OfferedPlan> FindOfferedByHandleAsync(string? handle, CancellationToken ct)
    {
        handle = handle?.Trim();
        if (string.IsNullOrEmpty(handle) || handle.Length > 100 || handle.StartsWith("handle:", StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, "planHandle is required and must be the handle of a plan returned by GET /api/plans.");
        var (plans, truncated) = await OfferedPlansAsync(ct);
        var found = plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle, StringComparison.Ordinal));
        if (found != null) return found;
        if (truncated) throw new BillingException(502, "The plan catalog is too large to verify the plan handle.");
        throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ------------------------------------------------------------------ subscriptions (shopper)

    private async Task<M.Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var response = await CallRaw(() => _client.Subscriptions.ReadSubscription(
            new R.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, ReadOptions, ct));
        return response.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    /// <summary>Loads a subscription and checks it belongs to the caller; not-owned and not-found both answer 404.</summary>
    private async Task<M.Subscription> LoadOwnedAsync(int id, string user, CancellationToken ct)
    {
        M.Subscription sub;
        try { sub = await ReadSubscriptionAsync(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw NotFoundSubscription(); }
        if (sub.Customer?.Reference == null || !string.Equals(sub.Customer.Reference, user, StringComparison.Ordinal))
            throw NotFoundSubscription();
        return sub;
    }

    private static BillingException NotFoundSubscription() => new(404, "Subscription not found.");

    private async Task<SubscriptionDto> ToDtoAsync(M.Subscription sub, CancellationToken ct) => new()
    {
        Id = sub.Id ?? 0,
        State = sub.State?.Value,
        PlanHandle = sub.Product?.Handle,
        PlanName = sub.Product?.Name,
        Paid = await IsPaidAsync(sub, ct),
        BalanceInCents = sub.BalanceInCents,
        CurrentPeriodEndsAt = sub.CurrentPeriodEndsAt,
        CancelAtEndOfPeriod = sub.CancelAtEndOfPeriod == true,
    };

    /// <summary>paid == the shopper owes nothing on the subscription.</summary>
    private async Task<bool> IsPaidAsync(M.Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents == null)
            throw new BillingException(502, "The billing system did not report the subscription balance.");
        if (sub.BalanceInCents > 0) return false;
        if (sub.State == SubscriptionState.PastDue || sub.State == SubscriptionState.Unpaid || sub.State == SubscriptionState.SoftFailure)
            return false;

        var site = await GetSiteAsync(ct);
        if (site.RelationshipInvoicingEnabled == true && sub.Id != null)
        {
            for (var page = 1; ; page++)
            {
                var batch = await CallRaw(() => _client.Invoices.ListInvoices(new R.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = 200,
                }, ReadOptions, ct));
                var invoices = batch.Invoices;
                if (invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0))
                    return false;
                if (invoices.Count < 200) break;
                if (page >= MaxInvoicePages)
                    throw new BillingException(502, "Too many open invoices to confirm the subscription is paid.");
            }
        }
        return true;
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(int id, string user, CancellationToken ct)
        => await ToDtoAsync(await LoadOwnedAsync(id, user, ct), ct);

    private async Task<M.Customer> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        var existing = await OrNull(() => CallRaw(() => _client.Customers.ReadCustomerByReference(
            new R.Customers.ReadCustomerByReferenceRequest { Reference = user }, ReadOptions, ct)));
        if (existing?.Customer != null) return existing.Customer;

        var email = user.Contains('@') ? user : user + "@eshop.invalid";
        var first = user.Contains('@') ? user[..user.IndexOf('@')] : user;
        if (string.IsNullOrWhiteSpace(first)) first = "Shopper";
        var created = await WriteAsync("customer:" + user,
            token => CallTyped<M.CustomerResponse, MaxioAdvancedBilling.Errors.CreateCustomerError>(
                () => _client.Customers.CreateCustomer(new R.Customers.CreateCustomerOperationRequest
                {
                    Body = new M.CreateCustomerRequest
                    {
                        Customer = new M.CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = user },
                    },
                }, WriteOptions, token), e => null),
            async token => await OrNull(() => CallRaw(() => _client.Customers.ReadCustomerByReference(
                new R.Customers.ReadCustomerByReferenceRequest { Reference = user }, ReadOptions, token))),
            ct);
        return created.Customer ?? throw new BillingException(502, "The billing system returned no customer.");
    }

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        var plan = await FindOfferedByHandleAsync(planHandle, ct);
        var site = await GetSiteAsync(ct);
        var customer = await EnsureCustomerAsync(user, ct);
        if (customer.Id == null) throw new BillingException(502, "The billing system returned a customer without an id.");

        // No card: the shopper is invoiced (remittance on Relationship Invoicing sites, invoice otherwise).
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var reference = "eshop:" + Guid.NewGuid().ToString("N");
        var created = await WriteAsync($"subscribe:{user}:{plan.Product.Handle}",
            token => CallTyped<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(new R.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new M.CreateSubscriptionRequest
                    {
                        Subscription = new M.CreateSubscription
                        {
                            ProductHandle = plan.Product.Handle,
                            CustomerId = customer.Id,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        },
                    },
                }, WriteOptions, token), e => e.TryGetErrorListResponse1(out var l) ? ListReason(l) : null),
            async token => await OrNull(() => CallTyped<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.FindSubscriptionError>(
                () => _client.Subscriptions.FindSubscription(new R.Subscriptions.FindSubscriptionRequest { Reference = reference }, ReadOptions, token),
                e => null)),
            ct);
        var sub = created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        return await ToDtoAsync(sub, ct);
    }

    private static bool InState(M.Subscription s, params SubscriptionState[] states)
        => states.Any(st => s.State == st);

    private static BillingException Conflict(M.Subscription s, string what)
        => new(409, $"The subscription is {s.State?.Value ?? "in an unknown state"}; {what}");

    private async Task<SubscriptionDto> ReloadAsync(int id, CancellationToken ct)
        => await ToDtoAsync(await ReadSubscriptionAsync(id, ct), ct);

    public async Task<SubscriptionDto> PauseAsync(int id, string user, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(id, user, ct);
        if (sub.State == SubscriptionState.OnHold || sub.State == SubscriptionState.Paused)
            throw Conflict(sub, "it is already paused.");
        if (InState(sub, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate,
                SubscriptionState.Pending, SubscriptionState.AwaitingSignup, SubscriptionState.TrialEnded))
            throw Conflict(sub, "it cannot be paused.");
        var result = await WriteAsync($"pause:{id}",
            token => CallTyped<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(new R.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, WriteOptions, token),
                e => e.TryGetErrorListResponse1(out var l) ? ListReason(l) : null),
            async token => OnlyIf(await ReadResponseAsync(id, token), s => s.State == SubscriptionState.OnHold),
            ct);
        return await ToDtoAsync(result.Subscription ?? await ReadSubscriptionAsync(id, ct), ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(int id, string user, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(id, user, ct);
        if (sub.State != SubscriptionState.OnHold)
            throw Conflict(sub, "only a paused subscription can be resumed.");
        var result = await WriteAsync($"resume:{id}",
            token => CallTyped<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(new R.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, WriteOptions, token),
                e => e.TryGetErrorListResponse1(out var l) ? ListReason(l) : null),
            async token => OnlyIf(await ReadResponseAsync(id, token), s => s.State != SubscriptionState.OnHold),
            ct);
        return await ToDtoAsync(result.Subscription ?? await ReadSubscriptionAsync(id, ct), ct);
    }

    public async Task<SubscriptionDto> CancelAsync(int id, string user, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(id, user, ct);
        if (InState(sub, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate))
            throw Conflict(sub, "it cannot be cancelled again.");
        var result = await WriteAsync($"cancel:{id}",
            token => CallTyped<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(new R.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, WriteOptions, token),
                e => e.TryGetCancelSubscriptionErrorResponse(out var u) && u != null
                    ? (u.TryGetErrorListResponse1(out var l) ? ListReason(l) : u.TryGetSingleErrorResponse1(out var s) ? s.Error : null)
                    : null),
            async token => OnlyIf(await ReadResponseAsync(id, token), s => s.State == SubscriptionState.Canceled),
            ct);
        return await ToDtoAsync(result.Subscription ?? await ReadSubscriptionAsync(id, ct), ct);
    }

    public async Task<SubscriptionDto> RestartAsync(int id, string user, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(id, user, ct);
        M.SubscriptionResponse result;
        if (sub.State == SubscriptionState.Canceled)
        {
            // PreserveBalance keeps what the shopper owed at cancellation (the default would clear it).
            result = await WriteAsync($"restart:{id}",
                token => CallTyped<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(
                    () => _client.SubscriptionStatus.ReactivateSubscription(new R.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new M.ReactivateSubscriptionRequest { PreserveBalance = true },
                    }, WriteOptions, token),
                    e => e.TryGetErrorListResponse1(out var l) ? ListReason(l) : null),
                async token => OnlyIf(await ReadResponseAsync(id, token), s => s.State != SubscriptionState.Canceled),
                ct);
        }
        else if (sub.CancelAtEndOfPeriod == true && sub.State == SubscriptionState.Active)
        {
            // A cancellation scheduled for the end of the period: withdraw it.
            result = await WriteAsync($"restart:{id}",
                async token =>
                {
                    await CallTyped<M.DelayedCancellationResponse, MaxioAdvancedBilling.Errors.CancelDelayedCancellationError>(
                        () => _client.SubscriptionStatus.CancelDelayedCancellation(new R.SubscriptionStatus.CancelDelayedCancellationRequest { SubscriptionId = id }, WriteOptions, token),
                        e => null);
                    return new M.SubscriptionResponse { Subscription = await ReadSubscriptionAsync(id, token) };
                },
                async token => OnlyIf(await ReadResponseAsync(id, token), s => s.CancelAtEndOfPeriod != true),
                ct);
        }
        else
        {
            throw Conflict(sub, "only a cancelled subscription can be restarted.");
        }
        return await ToDtoAsync(result.Subscription ?? await ReadSubscriptionAsync(id, ct), ct);
    }

    public async Task<SubscriptionDto> SwitchPlanAsync(int id, string user, string? planHandle, CancellationToken ct)
    {
        var plan = await FindOfferedByHandleAsync(planHandle, ct);
        var sub = await LoadOwnedAsync(id, user, ct);
        var target = plan.Product.Handle!;
        if (string.Equals(sub.Product?.Handle, target, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");

        Func<CancellationToken, Task<M.SubscriptionResponse>> call;
        if (InState(sub, SubscriptionState.Active, SubscriptionState.Trialing))
        {
            call = token => CallTyped<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new R.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new M.SubscriptionProductMigrationRequest { Migration = new M.SubscriptionProductMigration { ProductHandle = target } },
                }, WriteOptions, token),
                e => e.TryGetErrorListResponse1(out var l) ? ListReason(l) : null);
        }
        else
        {
            // Migration is refused for non-active subscriptions (including cancelled ones); a plain update is not.
            call = token => CallTyped<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new R.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { ProductHandle = target } },
                }, WriteOptions, token),
                e => e.TryGetErrorListResponse1(out var l) ? ListReason(l) : null);
        }

        await WriteAsync($"switch:{id}", call,
            async token => OnlyIf(await ReadResponseAsync(id, token), s => s.Product?.Handle == target),
            ct);
        var after = await ReadSubscriptionAsync(id, ct);
        if (after.Product?.Handle != target)
            throw new BillingException(502, "The billing system accepted the change but the subscription is not on the requested plan.");
        return await ToDtoAsync(after, ct);
    }

    private async Task<M.SubscriptionResponse> ReadResponseAsync(int id, CancellationToken ct)
        => new() { Subscription = await ReadSubscriptionAsync(id, ct) };

    private static M.SubscriptionResponse? OnlyIf(M.SubscriptionResponse r, Func<M.Subscription, bool> predicate)
        => r.Subscription != null && predicate(r.Subscription) ? r : null;

    // ------------------------------------------------------------------ usage

    public static DateOnly ParseDay(string? text, string what)
    {
        if (!DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, $"{what} must be a calendar date written YYYY-MM-DD.");
        return day;
    }

    public async Task<UsageResponse> GetUsageAsync(int id, string user, string? dateText, CancellationToken ct)
    {
        var day = ParseDay(dateText, "date");
        await LoadOwnedAsync(id, user, ct);

        var components = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new R.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, ReadOptions, ct));
        var result = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);

        foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent && x.ArchivedAt == null))
        {
            var dto = new UsageComponentDto { ComponentId = c!.ComponentId!.Value, Name = c.Name, UnitName = c.UnitName };
            for (var page = 1; ; page++)
            {
                var batch = await CallRaw(() => _client.SubscriptionComponents.ListUsages(new R.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c.ComponentId.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = 200,
                }, ReadOptions, ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    // since/until are midnights, the upper one inclusive: keep only rows created on the requested day.
                    if (u?.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    dto.Quantity += ReadQuantity(u.Quantity);
                }
                if (batch.Count < 200) break;
                if (page >= MaxUsagePages) { dto.Truncated = true; result.Truncated = true; break; }
            }
            result.Components.Add(dto);
        }
        return result;
    }

    private static decimal ReadQuantity(M.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        if (q.TryGetUnknown(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var n)) return n;
        return 0;
    }

    // ------------------------------------------------------------------ staff

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    private static long ToCents(decimal price)
    {
        if (price < 0 || price != decimal.Round(price, 2) || price > 1_000_000_000m)
            throw new BillingException(400, "price must be a non-negative amount with at most two decimals.");
        return (long)(price * 100m);
    }

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100) throw new BillingException(400, "name is required (at most 100 characters).");
        if (monthlyPrice == null) throw new BillingException(400, "monthlyPrice is required.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
        var cents = ToCents(monthlyPrice.Value);
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        // The brand must be one of the shop's catalog brands (by name, or by catalog brand id).
        var catalog = await _brands.ListAsync(ct);
        var wanted = brand.Trim();
        var chosen = catalog.FirstOrDefault(b => string.Equals(b.Brand, wanted, StringComparison.OrdinalIgnoreCase))
                     ?? (int.TryParse(wanted, NumberStyles.None, CultureInfo.InvariantCulture, out var brandId) ? catalog.FirstOrDefault(b => b.Id == brandId) : null);
        if (chosen == null)
            throw new BillingException(422, "brand must be one of the catalog brands: " + string.Join(", ", catalog.Select(b => b.Brand)) + ".");

        var existing = await OrNull(() => CallRaw(() => _client.Products.ReadProductByHandle(
            new R.Products.ReadProductByHandleRequest { ApiHandle = handle }, ReadOptions, ct)));
        if (existing != null) throw new BillingException(409, $"A plan with the handle '{handle}' already exists.");

        var familyId = await EnsureFamilyAsync(chosen, ct);
        var created = await WriteAsync("plan:" + handle,
            token => CallTyped<M.ProductResponse, MaxioAdvancedBilling.Errors.CreateProductError>(
                () => _client.Products.CreateProduct(new R.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new M.CreateOrUpdateProductRequest
                    {
                        Product = new M.CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, WriteOptions, token),
                e => e.TryGetErrorListResponse1(out var l) ? ListReason(l) : null),
            async token => await OrNull(() => CallRaw(() => _client.Products.ReadProductByHandle(
                new R.Products.ReadProductByHandleRequest { ApiHandle = handle }, ReadOptions, token))),
            ct);
        var product = created.Product ?? throw new BillingException(502, "The billing system returned no plan.");
        var site = await GetSiteAsync(ct);
        return ToPlanDto(new OfferedPlan(product, chosen.Brand), site.Currency);
    }

    /// <summary>A brand is a Maxio product family with the brand's name.</summary>
    private async Task<int> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        async Task<int?> FindAsync(CancellationToken token)
        {
            var list = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(new R.ProductFamilies.ListProductFamiliesRequest(), ReadOptions, token));
            return list.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f?.Id != null && f.ArchivedAt == null && string.Equals(f.Name, brand.Brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var found = await FindAsync(ct);
        if (found != null) return found.Value;
        var created = await WriteAsync($"family:{brand.Id}",
            token => CallTyped<M.ProductFamilyResponse, MaxioAdvancedBilling.Errors.CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new R.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new M.CreateProductFamilyRequest { ProductFamily = new M.CreateProductFamily { Name = brand.Brand } },
                }, WriteOptions, token),
                e => e.TryGetErrorListResponse1(out var l) ? ListReason(l) : null),
            async token =>
            {
                var id = await FindAsync(token);
                return id == null ? null : new M.ProductFamilyResponse { ProductFamily = new M.ProductFamily { Id = id } };
            },
            ct);
        return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing system returned no product family.");
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new BillingException(400, "currency must be a three-letter ISO currency code.");
        if (price == null || price < 0 || price != decimal.Round(price.Value, 2))
            throw new BillingException(400, "price must be a non-negative amount with at most two decimals.");
        var code = currency.Trim().ToUpperInvariant();

        var (plans, truncated) = await OfferedPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => p.Product.Id == planId);
        if (plan == null)
            throw truncated ? new BillingException(502, "The plan catalog is too large to verify the plan.") : new BillingException(404, "Plan not found.");
        var site = await GetSiteAsync(ct);
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the plan's own currency; change the plan's monthly price instead.");
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(422, $"{code} is not a currency configured on the billing site.");

        var pricePointId = plan.Product.DefaultProductPricePointId
                           ?? throw new BillingException(422, "The plan has no default price point to price in another currency.");

        async Task<M.ProductPricePoint> ReadPricePoint(CancellationToken token)
        {
            var r = await CallRaw(() => _client.ProductPricePoints.ReadProductPricePoint(new R.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, ReadOptions, token));
            return r.PricePoint;
        }

        var point = await ReadPricePoint(ct);
        if (point.TrialPriceInCents > 0 || point.InitialChargeInCents > 0)
            throw new BillingException(422, "The plan has a trial price or setup fee, which needs more than one price per currency.");

        var current = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
        async Task<M.CurrencyPricesResponse?> Matches(CancellationToken token)
        {
            var p = await ReadPricePoint(token);
            var hit = p.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
            return hit != null && (decimal?)hit.Price == price ? new M.CurrencyPricesResponse { CurrencyPrices = p.CurrencyPrices! } : null;
        }

        var key = $"ccy:{planId}:{code}";
        if (current?.Id != null)
        {
            await WriteAsync(key,
                token => CallTyped<M.CurrencyPricesResponse, MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new R.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new M.UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new M.UpdateCurrencyPrice { Id = current.Id.Value, Price = (double)price.Value }],
                        },
                    }, WriteOptions, token),
                    ErrorMapReason),
                Matches, ct);
        }
        else
        {
            if (price != decimal.Truncate(price.Value))
                throw new BillingException(400, "price must be a whole number of currency units when a currency is priced for the first time.");
            await WriteAsync(key,
                token => CallTyped<M.CurrencyPricesResponse, MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(new R.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new M.CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new M.CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }],
                        },
                    }, WriteOptions, token),
                    ErrorMapReason),
                Matches, ct);
        }

        // Prove the stored price is the requested one (a price point on the site exchange rate serves its own).
        if (await Matches(ct) == null)
            throw new BillingException(409, $"The billing system did not keep the {code} price that was set; the plan may follow the site's exchange rate.");
        return new CurrencyPriceDto { PlanId = planId, Currency = code, Price = price.Value };
    }

    private static string? ErrorMapReason(MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError e)
        => e.TryGetErrorArrayMapResponse1(out var m) && m?.Errors != null
            ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null;

    private static string? ErrorMapReason(MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError e)
        => e.TryGetErrorArrayMapResponse1(out var m) && m?.Errors != null
            ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null;

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, string? dateText, CancellationToken ct)
    {
        var day = ParseDay(dateText, "date");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "date must be in the future.");

        M.Subscription sub;
        try { sub = await ReadSubscriptionAsync(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw NotFoundSubscription(); }
        if (InState(sub, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate,
                SubscriptionState.Pending, SubscriptionState.AwaitingSignup))
            throw Conflict(sub, "a next billing date cannot be set on it.");

        async Task<M.SubscriptionResponse> Send(TimeSpan offset, CancellationToken token)
            => await CallTyped<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new R.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new M.UpdateSubscriptionRequest
                    {
                        Subscription = new M.UpdateSubscription
                        {
                            NextBillingAt = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset),
                        },
                    },
                }, WriteOptions, token),
                e => e.TryGetErrorListResponse1(out var l) ? ListReason(l) : null);

        bool Lands(M.Subscription s) => s.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(s.CurrentPeriodEndsAt.Value.DateTime) == day;

        var result = await WriteAsync(null, token => Send(TimeSpan.Zero, token),
            async token => OnlyIf(await ReadResponseAsync(id, token), Lands), ct);
        var after = result.Subscription;
        if (after == null || !Lands(after))
        {
            // The site's own offset is on the reply: send the same date at noon there (a PUT is idempotent).
            var offset = after?.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
            await WriteAsync(null, token => Send(offset, token), async token => OnlyIf(await ReadResponseAsync(id, token), Lands), ct);
            after = await ReadSubscriptionAsync(id, ct);
            if (!Lands(after))
                throw new BillingException(502, "The billing system accepted the date but the subscription is not scheduled to bill on it.");
        }
        return new NextBillingDateDto { SubscriptionId = id, NextBillingDate = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
    }
}
