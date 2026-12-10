using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MaxSubscription = MaxioAdvancedBilling.Models.Subscription;
using MaxProduct = MaxioAdvancedBilling.Models.Product;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// All Maxio calls of the billing endpoints. Maxio is the system of record; the app only keeps
/// short-lived claims (BillingClaim) that stop the same write being sent twice.
/// Shopper operations live in this file; staff operations in BillingService.Admin.cs.
/// </summary>
public partial class BillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimExpiry = TimeSpan.FromMinutes(5);
    // The app owns write retries: no write is resent by the SDK.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands, ILogger<BillingService> log)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _log = log;
    }

    // ---------------------------------------------------------------- endpoint plumbing

    /// <summary>Runs one endpoint body under the 60 s budget and turns failures into 4xx/5xx answers.</summary>
    public async Task<IResult> Run(Func<CancellationToken, Task<IResult>> body, CancellationToken requestAborted)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(Budget);
        try
        {
            return await body(budget.Token);
        }
        catch (BillingException ex)
        {
            return Fail(ex.Status, ex.Message);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Fail(504, "Maxio did not answer within the time budget.");
        }
    }

    public static IResult Fail(int status, string reason) =>
        Results.Json(new { statusCode = status, message = reason }, statusCode: status);

    public static string RequireUser(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no user name.");
        return name.Trim();
    }

    public static string CustomerReference(string userName) => "eshop:" + userName.Trim().ToLowerInvariant();

    // ---------------------------------------------------------------- Maxio call wrapper

    private async Task<T> Call<T, TErr>(Func<CancellationToken, Task<T>> op, CancellationToken ct, Func<TErr, string?>? reason = null) where TErr : class
    {
        try
        {
            return await op(ct);
        }
        catch (ApiException<TErr> ex)
        {
            var text = reason?.Invoke(ex.Error) ?? RawReason(ex.Error);
            var code = (int)ex.StatusCode;
            _log.LogWarning("Maxio answered {Status} for {Call}: {Reason}", code, ex.Message, text);
            if (code >= 500) throw new OutcomeUnknownException("Maxio failed to answer (HTTP " + code + ").", ex);
            throw code switch
            {
                404 => new BillingException(404, text ?? "Not found in Maxio."),
                400 or 422 => new BillingException(422, text ?? "Maxio refused the request."),
                409 => new BillingException(409, text ?? "Maxio reports a conflict."),
                _ => new BillingException(502, "Billing system rejected the call (HTTP " + code + ")."),
            };
        }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Maxio response could not be read");
            if ((int)ex.StatusCode >= 400 && (int)ex.StatusCode < 500)
                throw new BillingException(422, "Maxio refused the request (HTTP " + (int)ex.StatusCode + ").", ex);
            throw new OutcomeUnknownException("Maxio returned a response that could not be processed.", ex);
        }
        catch (SdkConnectionException ex)   // includes SdkTimeoutException
        {
            _log.LogError(ex, "Maxio unreachable or timed out");
            throw new OutcomeUnknownException("Maxio did not answer.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing system credentials are not usable.", ex);
        }
    }

    private static string? RawReason(object? error)
    {
        RawError? raw = error as RawError;
        if (raw is null && error is ApiError api) api.TryGetRawError(out raw);
        if (raw is null) return null;
        var s = raw.ReadAsString();
        if (string.IsNullOrWhiteSpace(s)) return null;
        return s.Length > 300 ? s[..300] : s;
    }

    private static string? Join(IReadOnlyList<string>? errors) => errors is { Count: > 0 } ? string.Join("; ", errors) : null;

    // ---------------------------------------------------------------- claims (duplicate prevention)

    private async Task Claim(string operation, string key)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            _db.BillingClaims.Add(new BillingClaim { Operation = operation, Key = key, State = BillingClaim.InFlight, ClaimedAt = DateTime.UtcNow });
            try
            {
                await _db.SaveChangesAsync();
                return;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                _db.ChangeTracker.Clear();
                if (attempt == 0)
                {
                    var old = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Operation == operation && c.Key == key);
                    if (old is not null && DateTime.UtcNow - old.ClaimedAt > ClaimExpiry)
                    {
                        _db.BillingClaims.Remove(old);
                        try { await _db.SaveChangesAsync(); continue; }
                        catch (Exception) { _db.ChangeTracker.Clear(); }
                    }
                }
                throw new BillingException(409, "The same request is already in progress; retry shortly.");
            }
        }
    }

    private async Task Release(string operation, string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var c = await _db.BillingClaims.FirstOrDefaultAsync(x => x.Operation == operation && x.Key == key);
            if (c is not null) { _db.BillingClaims.Remove(c); await _db.SaveChangesAsync(); }
        }
        catch (Exception ex) { _log.LogError(ex, "Could not release claim {Operation}/{Key}", operation, key); }
    }

    private async Task MarkUnknown(string operation, string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var c = await _db.BillingClaims.FirstOrDefaultAsync(x => x.Operation == operation && x.Key == key);
            if (c is not null) { c.State = BillingClaim.Unknown; await _db.SaveChangesAsync(); }
        }
        catch (Exception ex) { _log.LogError(ex, "Could not mark claim {Operation}/{Key} unknown", operation, key); }
    }

    /// <summary>
    /// claim -> SDK write (no SDK retries) -> release. When the connection fails after Maxio may have acted,
    /// the outcome is settled here by re-reading Maxio (<paramref name="settle"/>): non-null means the write landed.
    /// </summary>
    private async Task<T> Write<T, TErr>(string operation, string key, Func<CancellationToken, Task<T>> call, Func<CancellationToken, Task<T?>> settle,
        CancellationToken ct, Func<TErr, string?>? reason = null) where T : class where TErr : class
    {
        await Claim(operation, key);
        try
        {
            var result = await Call(call, ct, reason);
            await Release(operation, key);
            return result;
        }
        catch (OutcomeUnknownException ex)
        {
            using var settleBudget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                var found = await settle(settleBudget.Token);
                await Release(operation, key);
                if (found is not null) return found;
                throw new BillingException(502, "Maxio did not apply the change; nothing was changed.", ex);
            }
            catch (BillingException) { throw; }
            catch (Exception settleEx)
            {
                _log.LogError(settleEx, "Could not settle outcome of {Operation}/{Key}", operation, key);
                await MarkUnknown(operation, key);
                throw new OutcomeUnknownException("The outcome is unknown; retry later.", ex);
            }
        }
        catch (OperationCanceledException ex)
        {
            await MarkUnknown(operation, key);
            throw new OutcomeUnknownException("The outcome is unknown; retry later.", ex);
        }
        catch (BillingException)
        {
            await Release(operation, key);
            throw;
        }
    }

    private static string? ListReason(ErrorListResponse1? e) => Join(e?.Errors);

    // ---------------------------------------------------------------- reads

    private async Task<MaxSubscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await Call<SubscriptionResponse, RawError>(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);
        return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    /// <summary>The subscription, only when it belongs to the caller (customer reference derived from the JWT).</summary>
    public async Task<MaxSubscription> OwnedSubscription(int id, string userName, CancellationToken ct)
    {
        MaxSubscription sub;
        try { sub = await ReadSub(id, ct); }
        catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!string.Equals(sub.Customer?.Reference, CustomerReference(userName), StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Site> ReadSite(CancellationToken ct)
    {
        var r = await Call<SiteResponse, RawError>(t => _client.Sites.ReadSite(cancellationToken: t), ct);
        return r.Site ?? throw new BillingException(502, "Maxio returned no site.");
    }

    public async Task<(List<MaxProduct> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var plans = new List<MaxProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var batch = await Call<IReadOnlyList<ProductResponse>, RawError>(
                t => _client.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: t), ct);
            plans.AddRange(batch.Select(b => b.Product).Where(x => x.ArchivedAt is null && x.RequireCreditCard != true));
            if (batch.Count < PageSize) return (plans, false);
        }
        return (plans, true);
    }

    private async Task<MaxProduct> OfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(x => string.Equals(x.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated) throw new BillingException(502, "The plan catalogue could not be read completely.");
        throw new BillingException(404, "Plan '" + handle + "' is not offered.");
    }

    private static PlanDto ToPlanDto(MaxProduct p)
    {
        int? brandId = null;
        var h = p.ProductFamily?.Handle;
        if (h is not null && h.StartsWith("brand-", StringComparison.Ordinal) && int.TryParse(h.AsSpan(6), out var b)) brandId = b;
        return new PlanDto(p.Id, p.Handle, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value, brandId, p.ProductFamily?.Name);
    }

    public async Task<IResult> ListPlans(CancellationToken ct)
    {
        var (plans, truncated) = await OfferedPlans(ct);
        return Results.Ok(new PlanListResponse(plans.Select(ToPlanDto).ToList(), truncated));
    }

    // paid: nothing owed. balance_in_cents is the outstanding balance; open invoices with a due amount and past_due/unpaid states also mean money is owed.
    private async Task<SubscriptionDto> ToDto(MaxSubscription s, CancellationToken ct)
    {
        var balance = s.BalanceInCents ?? throw new BillingException(502, "Maxio did not report the subscription balance.");
        var paid = balance <= 0 && s.State != SubscriptionState.PastDue && s.State != SubscriptionState.Unpaid;
        var basis = "balance";
        if (paid && s.Id is int id)
        {
            basis = "balance+invoices";
            var capped = true;
            for (var page = 1; page <= 5 && paid; page++)
            {
                var p = page;
                var r = await Call<ListInvoicesResponse, RawError>(t => _client.Invoices.ListInvoices(
                    new ListInvoicesRequest { SubscriptionId = id, Status = InvoiceStatus.Open, Page = p, PerPage = PageSize }, cancellationToken: t), ct);
                if (r.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)) paid = false;
                if (r.Invoices.Count < PageSize) { capped = false; break; }
            }
            if (capped && paid) basis = "balance";
        }
        return new SubscriptionDto(s.Id, s.State?.Value, s.Product?.Handle, s.Product?.Name, paid, balance, basis, s.CurrentPeriodEndsAt, s.CreatedAt);
    }

    public async Task<IResult> GetSubscription(int id, string user, CancellationToken ct)
        => Results.Ok(await ToDto(await OwnedSubscription(id, user, ct), ct));

    // ---------------------------------------------------------------- subscribe

    private async Task<int> FindOrCreateCustomer(string userName, CancellationToken ct)
    {
        var reference = CustomerReference(userName);
        try
        {
            var found = await Call<CustomerResponse, RawError>(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), ct);
            if (found.Customer.Id is int existing) return existing;
        }
        catch (BillingException ex) when (ex.Status == 404) { /* no customer yet */ }

        var local = userName.Contains('@') ? userName[..userName.IndexOf('@')] : userName;
        var email = userName.Contains('@') ? userName : userName + "@eshop.invalid";
        var created = await Write<CustomerResponse, CreateCustomerError>("customer", reference,
            t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = reference } },
            }, NoRetry, t),
            async t =>
            {
                try { return await Call<CustomerResponse, RawError>(x => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: x), t); }
                catch (BillingException ex) when (ex.Status == 404) { return null; }
            }, ct);
        return created.Customer.Id ?? throw new BillingException(502, "Maxio returned no customer id.");
    }

    public async Task<IResult> Subscribe(string? planHandle, string userName, CancellationToken ct)
    {
        var plan = await OfferedPlan(planHandle, ct);
        var site = await ReadSite(ct);
        // No card details: never Automatic. Remittance on relationship-invoicing sites, Invoice otherwise.
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var customerId = await FindOrCreateCustomer(userName, ct);
        var reference = Guid.NewGuid().ToString("N");
        var handle = plan.Handle!;

        var created = await Write<SubscriptionResponse, CreateSubscriptionError>("subscribe", CustomerReference(userName) + "|" + handle,
            t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription { ProductHandle = handle, CustomerId = customerId, PaymentCollectionMethod = method, Reference = reference },
                },
            }, NoRetry, t),
            async t =>
            {
                try { return await Call<SubscriptionResponse, FindSubscriptionError>(x => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: x), t); }
                catch (BillingException ex) when (ex.Status == 404) { return null; }
            }, ct,
            e => e.TryGetErrorListResponse1(out var v) ? ListReason(v) : null);
        var sub = created.Subscription;
        return Results.Created($"api/subscriptions/{sub.Id}", await ToDto(sub, ct));
    }

    // ---------------------------------------------------------------- status changes

    public async Task<IResult> Pause(int id, string user, CancellationToken ct)
    {
        var sub = await OwnedSubscription(id, user, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, "Only an active or trialing subscription can be paused (state: " + sub.State?.Value + ").");
        await Write<SubscriptionResponse, PauseSubscriptionError>("pause", id.ToString(),
            t => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id, Body = new PauseRequest() }, NoRetry, t),
            async t => { var s = await ReadSub(id, t); return s.State == SubscriptionState.OnHold ? new SubscriptionResponse { Subscription = s } : null; }, ct,
            e => e.TryGetErrorListResponse1(out var v) ? ListReason(v) : null);
        return Results.Ok(await ToDto(await ReadSub(id, ct), ct));
    }

    public async Task<IResult> Resume(int id, string user, CancellationToken ct)
    {
        var sub = await OwnedSubscription(id, user, ct);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, "Only a paused (on hold) subscription can be resumed (state: " + sub.State?.Value + ").");
        await Write<SubscriptionResponse, ResumeSubscriptionError>("resume", id.ToString(),
            t => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            async t => { var s = await ReadSub(id, t); return s.State != SubscriptionState.OnHold ? new SubscriptionResponse { Subscription = s } : null; }, ct,
            e => e.TryGetErrorListResponse1(out var v) ? ListReason(v) : null);
        return Results.Ok(await ToDto(await ReadSub(id, ct), ct));
    }

    public async Task<IResult> Cancel(int id, string user, CancellationToken ct)
    {
        var sub = await OwnedSubscription(id, user, ct);
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
            throw new BillingException(409, "The subscription is already " + sub.State?.Value + ".");
        await Write<SubscriptionResponse, CancelSubscriptionError>("cancel", id.ToString(),
            t => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions() },
            }, NoRetry, t),
            async t => { var s = await ReadSub(id, t); return s.State == SubscriptionState.Canceled ? new SubscriptionResponse { Subscription = s } : null; }, ct);
        return Results.Ok(await ToDto(await ReadSub(id, ct), ct));
    }

    public async Task<IResult> Restart(int id, string user, CancellationToken ct)
    {
        var sub = await OwnedSubscription(id, user, ct);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, "Only a canceled subscription can be restarted (state: " + sub.State?.Value + ").");
        await Write<SubscriptionResponse, ReactivateSubscriptionError>("restart", id.ToString(),
            t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) },
            }, NoRetry, t),
            async t => { var s = await ReadSub(id, t); return s.State != SubscriptionState.Canceled ? new SubscriptionResponse { Subscription = s } : null; }, ct,
            e => e.TryGetErrorListResponse1(out var v) ? ListReason(v) : null);
        return Results.Ok(await ToDto(await ReadSub(id, ct), ct));
    }

    public async Task<IResult> Switch(int id, string? planHandle, string user, CancellationToken ct)
    {
        var sub = await OwnedSubscription(id, user, ct);
        var plan = await OfferedPlan(planHandle, ct);
        var target = plan.Handle!;
        if (string.Equals(sub.Product?.Handle, target, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on plan '" + target + "'.");

        Task<SubscriptionResponse?> Settle(CancellationToken t) => SettleSwitch(id, target, t);
        if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
        {
            await Write<SubscriptionResponse, MigrateSubscriptionProductError>("switch", id.ToString(),
                t => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target } },
                }, NoRetry, t), Settle, ct,
                e => e.TryGetErrorListResponse1(out var v) ? ListReason(v) : null);
        }
        else
        {
            await Write<SubscriptionResponse, UpdateSubscriptionError>("switch", id.ToString(),
                t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } },
                }, NoRetry, t), Settle, ct,
                e => e.TryGetErrorListResponse1(out var v) ? ListReason(v) : null);
        }
        return Results.Ok(await ToDto(await ReadSub(id, ct), ct));
    }

    private async Task<SubscriptionResponse?> SettleSwitch(int id, string target, CancellationToken t)
    {
        var s = await ReadSub(id, t);
        return string.Equals(s.Product?.Handle, target, StringComparison.Ordinal) ? new SubscriptionResponse { Subscription = s } : null;
    }

    // ---------------------------------------------------------------- usage for a day

    public async Task<IResult> Usage(int id, string? dateText, string user, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        var sub = await OwnedSubscription(id, user, ct);
        var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;   // Maxio answers in the site's time zone
        var since = new DateTimeOffset(day.Date.AddDays(-1), offset);
        var until = new DateTimeOffset(day.Date.AddDays(2), offset);

        var components = await Call<IReadOnlyList<SubscriptionComponentResponse>, RawError>(
            t => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);
        var truncated = components.Count >= PageSize;
        var entries = new List<UsageEntryDto>();
        foreach (var c in components.Select(x => x.Component).Where(x => x.Kind == ComponentKind.MeteredComponent && x.ComponentId is not null))
        {
            decimal sum = 0;
            var cid = c.ComponentId!.Value;
            for (var page = 1; page <= MaxPages; page++)
            {
                var p = page;
                var batch = await Call<IReadOnlyList<UsageResponse>, RawError>(t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = cid,
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PageSize,
                }, cancellationToken: t), ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is not DateTimeOffset at || at.Date != day.Date) continue;
                    sum += QuantityOf(u.Quantity);
                }
                if (batch.Count < PageSize) break;
                if (page == MaxPages) truncated = true;
            }
            entries.Add(new UsageEntryDto(c.ComponentId, c.Name, c.UnitName, sum));
        }
        return Results.Ok(new UsageResponseDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), entries.Sum(e => e.Quantity), entries, truncated));
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "Maxio reported a usage quantity in an unknown form.");
    }
}
