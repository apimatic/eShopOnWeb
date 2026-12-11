using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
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
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice, int BrandId, string? BrandName);
public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Complete);
public record SubscriptionDto(int Id, string State, string? PlanHandle, string? PlanName, bool Paid, decimal BalanceDue,
    DateTimeOffset? NextBillingDate, DateTimeOffset? CanceledAt);
public record UsageRecordDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt);
public record ComponentUsageDto(int ComponentId, string? ComponentHandle, string? Name, string? UnitName, decimal TotalQuantity, IReadOnlyList<UsageRecordDto> Usages);
public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

/// <summary>All Maxio-backed billing operations. Failures the app cannot carry out are BillingExceptions (4xx/5xx + reason).</summary>
public class MaxioBillingService
{
    private const string BrandFamilyPrefix = "eshop-brand-";
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingContext _db;
    private readonly CatalogContext _catalog;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, BillingContext db, CatalogContext catalog,
        IMemoryCache cache, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _db = db;
        _catalog = catalog;
        _cache = cache;
        _log = log;
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>Runs an operation under one total budget.</summary>
    public async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> op, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await op(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    private static int MapStatus(HttpStatusCode s) => (int)s switch
    {
        404 => 404,
        409 => 409,
        422 => 422,
        400 => 400,
        _ => 502, // 401/403 = our credentials, 429 = our quota, 5xx = provider: not the caller's fault
    };

    private BillingException Fail(HttpStatusCode status, string? detail, Exception ex)
    {
        var code = MapStatus(status);
        _log.LogWarning("Maxio answered {Status}: {Detail}", (int)status, detail);
        var msg = !string.IsNullOrWhiteSpace(detail)
            ? detail!
            : code == 404 ? "Not found in the billing system."
            : code == 502 ? "The billing system is unavailable."
            : $"The billing system refused the request (HTTP {(int)status}).";
        return new BillingException(code, msg, ex);
    }

    private BillingException Transport(Exception ex) => ex switch
    {
        SdkTimeoutException => new BillingException(504, "The billing system did not answer in time.", ex),
        ResponseDeserializationException => new BillingException(502, "The billing system returned a response that could not be processed.", ex),
        _ => new BillingException(502, "The billing system is unreachable.", ex),
    };

    /// <summary>Call whose operation throws a typed error (Case A). detail extracts Maxio's reason.</summary>
    private async Task<T> CallA<T, TErr>(Func<Task<T>> call, Func<TErr, string?> detail) where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex) { throw Fail(ex.StatusCode, detail(ex.Error), ex); }
        catch (ApiException<RawError> ex) { throw Fail(ex.StatusCode, null, ex); }
        catch (ResponseDeserializationException ex) { throw Transport(ex); }
        catch (SdkException ex) when (ex is not ApiException) { throw Transport(ex); }
    }

    /// <summary>Call whose operation throws RawError (Case B).</summary>
    private async Task<T> CallB<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) { throw Fail(ex.StatusCode, null, ex); }
        catch (ResponseDeserializationException ex) { throw Transport(ex); }
        catch (SdkException ex) when (ex is not ApiException) { throw Transport(ex); }
    }

    private static string? Msg(ErrorListResponse1? e) => e?.Errors is { Count: > 0 } l ? string.Join("; ", l) : null;

    private static string? MsgMap(ErrorArrayMapResponse1? e) =>
        e?.Errors is { Count: > 0 } m ? string.Join("; ", m.Select(kv => $"{kv.Key}: {kv.Value.GetRawText()}")) : null;

    /// <summary>
    /// A write whose connection failed after Maxio may have acted: re-read and settle instead of reporting failure.
    /// settle returns the confirmed result, or null when the write did not land.
    /// </summary>
    private async Task<T> Settled<T>(Func<Task<T>> write, Func<Task<T?>> settle, string what) where T : class
    {
        try { return await write(); }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            _log.LogWarning(ex, "Outcome of {What} unknown; re-reading Maxio", what);
            T? found = null;
            try { found = await settle(); } catch (Exception e) when (e is not OperationCanceledException) { }
            if (found != null) return found;
            throw new BillingException(504, $"The outcome of {what} could not be confirmed. Check the current state before retrying.", ex);
        }
    }

    // ------------------------------------------------------------------ site facts

    private async Task<Site> GetSiteAsync(CancellationToken ct, bool refresh = false)
    {
        if (!refresh && _cache.TryGetValue("maxio-site", out Site? cached) && cached != null) return cached;
        var site = (await CallB(() => _client.Sites.ReadSite(cancellationToken: ct))).Site
                   ?? throw new BillingException(502, "The billing system returned no site information.");
        _cache.Set("maxio-site", site, TimeSpan.FromMinutes(10));
        return site;
    }

    // ------------------------------------------------------------------ customers

    private static string FirstNameOf(string userName)
    {
        var local = userName.Split('@')[0];
        return string.IsNullOrWhiteSpace(local) ? "Shopper" : local;
    }

    private async Task<int?> FindCustomerByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
        catch (ApiException<RawError> ex) { throw Fail(ex.StatusCode, null, ex); }
        catch (ResponseDeserializationException ex) { throw Transport(ex); }
        catch (SdkException ex) when (ex is not ApiException) { throw Transport(ex); }
    }

    private async Task SaveLinkAsync(string userName, int customerId, CancellationToken ct)
    {
        var link = await _db.CustomerLinks.FirstOrDefaultAsync(l => l.UserName == userName, ct);
        if (link == null) _db.CustomerLinks.Add(new MaxioCustomerLink { UserName = userName, MaxioCustomerId = customerId });
        else link.MaxioCustomerId = customerId;
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception e) when (IsConflict(e)) { _db.ChangeTracker.Clear(); }
    }

    /// <summary>Gets or creates the shopper's Maxio customer. The link row is the claim, taken before CreateCustomer.</summary>
    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var existing = await _db.CustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == userName, ct);
        if (existing?.MaxioCustomerId != null) return existing.MaxioCustomerId.Value;

        if (existing == null)
        {
            try
            {
                _db.CustomerLinks.Add(new MaxioCustomerLink { UserName = userName });
                await _db.SaveChangesAsync(ct); // claim
            }
            catch (Exception e) when (IsConflict(e))
            {
                _db.ChangeTracker.Clear(); // somebody else is creating this customer: fall through to the read
            }
        }

        var found = await FindCustomerByReferenceAsync(userName, ct);
        if (found == null)
        {
            var body = new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = FirstNameOf(userName),
                        LastName = "Shopper",
                        Email = userName,
                        Reference = userName,
                    }
                }
            };
            try
            {
                var created = await Settled(
                    () => CallA<CustomerResponse, CreateCustomerError>(
                        () => _client.Customers.CreateCustomer(body, cancellationToken: ct),
                        _ => null),
                    async () => (await FindCustomerByReferenceAsync(userName, ct)) is int id
                        ? new CustomerResponse { Customer = new Customer { Id = id, Reference = userName } } : null,
                    "creating the billing customer");
                found = created.Customer?.Id;
            }
            catch (BillingException) // lost a race with another creator: the customer exists now
            {
                found = await FindCustomerByReferenceAsync(userName, ct);
                if (found == null) throw;
            }
        }
        if (found == null) throw new BillingException(502, "The billing system did not return a customer.");
        await SaveLinkAsync(userName, found.Value, ct);
        return found.Value;
    }

    // ------------------------------------------------------------------ plans

    private static int? BrandIdOf(Product p)
    {
        var h = p.ProductFamily?.Handle;
        return h != null && h.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal) &&
               int.TryParse(h.AsSpan(BrandFamilyPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    private static bool IsOffered(Product p, IReadOnlyDictionary<int, string> brands) =>
        p.ArchivedAt == null && p.RequireCreditCard != true && p.Id != null && !string.IsNullOrEmpty(p.Handle) &&
        BrandIdOf(p) is int b && brands.ContainsKey(b);

    private static PlanDto ToDto(Product p, IReadOnlyDictionary<int, string> brands)
    {
        var b = BrandIdOf(p)!.Value;
        return new PlanDto(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, p.Description, (p.PriceInCents ?? 0) / 100m, b, brands.GetValueOrDefault(b));
    }

    private async Task<Dictionary<int, string>> BrandsAsync(CancellationToken ct) =>
        await _catalog.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, ct);

    /// <summary>The set of plans a shopper may subscribe to. Never partial: hitting the page cap is a 503.</summary>
    private async Task<List<PlanDto>> OfferedPlansAsync(CancellationToken ct)
    {
        var brands = await BrandsAsync(ct);
        var result = new List<PlanDto>();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages)
                throw new BillingException(503, "The plan list is too large to return completely right now.");
            var p1 = page;
            var batch = await CallB(() => _client.Products.ListProducts(new ListProductsRequest { Page = p1, PerPage = PerPage }, cancellationToken: ct));
            foreach (var pr in batch)
                if (pr.Product is { } p && IsOffered(p, brands)) result.Add(ToDto(p, brands));
            if (batch.Count < PerPage) break;
        }
        return result;
    }

    public Task<PlansResponse> ListPlansAsync(CancellationToken ct) => Bounded(async t =>
        new PlansResponse(await OfferedPlansAsync(t), true), ct);

    private async Task<PlanDto> RequireOfferedAsync(string? handle, string field, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, $"{field} is required.");
        var plan = (await OfferedPlansAsync(ct)).FirstOrDefault(p => p.Handle == handle.Trim());
        return plan ?? throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ------------------------------------------------------------------ subscriptions

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await CallB(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    /// <summary>Reads the subscription and checks it belongs to the caller. Anything else is a 404.</summary>
    private async Task<Subscription> OwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var notFound = new BillingException(404, "Subscription not found.");
        var link = await _db.CustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == userName, ct);
        int? customerId = link?.MaxioCustomerId;
        if (customerId == null)
        {
            customerId = await FindCustomerByReferenceAsync(userName, ct);
            if (customerId == null) throw notFound;
            await SaveLinkAsync(userName, customerId.Value, ct);
        }
        Subscription sub;
        try { sub = await ReadSubscriptionAsync(subscriptionId, ct); }
        catch (BillingException e) when (e.StatusCode == 404) { throw notFound; }
        if (sub.Customer?.Id != customerId || sub.Customer?.Reference != userName) throw notFound;
        return sub;
    }

    private static bool Is(SubscriptionState? s, params SubscriptionState[] any) => s != null && any.Any(a => s == a);

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
    {
        var (paid, due) = await ComputePaidAsync(s, ct);
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Handle, s.Product?.Name, paid, due,
            s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    /// <summary>paid == the shopper owes nothing: no balance, no bad dunning state, no open invoice with an amount due.</summary>
    private async Task<(bool Paid, decimal Due)> ComputePaidAsync(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is null || s.State is null) return (false, 0);
        var due = Math.Max(s.BalanceInCents.Value, 0) / 100m;
        var paid = s.BalanceInCents.Value <= 0 &&
                   !Is(s.State, SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure);

        decimal invoiceDue = 0;
        var complete = false;
        for (var page = 1; page <= 10; page++)
        {
            var p1 = page;
            var inv = await CallB(() => _client.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = p1, PerPage = PerPage }, cancellationToken: ct));
            foreach (var i in inv.Invoices)
            {
                if (!decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) d = 1; // unreadable: assume owed
                if (d > 0) invoiceDue += d;
            }
            if (inv.Invoices.Count < PerPage) { complete = true; break; }
        }
        if (invoiceDue > 0) paid = false;
        if (!complete) paid = false; // cap hit: never claim "paid" on partial information
        return (paid, Math.Max(due, invoiceDue));
    }

    private async Task<CollectionMethod> CollectionAsync(CancellationToken ct)
    {
        var site = await GetSiteAsync(ct);
        return site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    private static bool IsConflict(Exception e) => e is DbUpdateException or InvalidOperationException or ArgumentException;

    private async Task ReleaseSubscriptionClaimAsync(string userName, string handle)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.UserName == userName && c.PlanHandle == handle);
        if (row != null) { _db.SubscriptionClaims.Remove(row); await _db.SaveChangesAsync(); }
    }

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) => Bounded(async t =>
    {
        var plan = await RequireOfferedAsync(planHandle, "planHandle", t);
        var customerId = await EnsureCustomerAsync(userName, t);
        var method = await CollectionAsync(t);

        try
        {
            _db.SubscriptionClaims.Add(new MaxioSubscriptionClaim { UserName = userName, PlanHandle = plan.Handle });
            await _db.SaveChangesAsync(t); // claim, before the SDK call
        }
        catch (Exception e) when (IsConflict(e))
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, "You already hold a subscription to this plan. Restart it if it was cancelled.");
        }

        var reference = Guid.NewGuid().ToString();
        var req = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = method,
                    Reference = reference,
                }
            }
        };
        try
        {
            var created = await Settled(
                () => CallA<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(req, cancellationToken: t),
                    e => e.TryGetErrorListResponse1(out var b) ? Msg(b) : null),
                async () => await FindByReferenceAsync(reference, t),
                "creating the subscription");
            var sub = created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            var claim = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.UserName == userName && c.PlanHandle == plan.Handle, t);
            if (claim != null) { claim.SubscriptionId = sub.Id; await _db.SaveChangesAsync(t); }
            _log.LogInformation("Subscription {Id} created on plan {Plan}", sub.Id, plan.Handle);
            return await ToDtoAsync(sub, t);
        }
        catch (BillingException e) when (e.StatusCode != 504)
        {
            await ReleaseSubscriptionClaimAsync(userName, plan.Handle); // provider refused: release the claim
            throw;
        }
    }, ct);

    private async Task<SubscriptionResponse?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    public Task<SubscriptionDto> GetSubscriptionAsync(string userName, int id, CancellationToken ct) => Bounded(async t =>
        await ToDtoAsync(await OwnedAsync(userName, id, t), t), ct);

    // --- pause / resume / cancel / restart

    /// <summary>Transition write with unknown-outcome settling by re-reading the subscription.</summary>
    private Task<SubscriptionResponse> Transition(int id, Func<Task<SubscriptionResponse>> write, Func<Subscription, bool> done, string what, CancellationToken ct) =>
        Settled(write, async () =>
        {
            var s = await ReadSubscriptionAsync(id, ct);
            return done(s) ? new SubscriptionResponse { Subscription = s } : null;
        }, what);

    public Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct) => Bounded(async t =>
    {
        var s = await OwnedAsync(userName, id, t);
        if (!Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409, $"A subscription in state '{s.State?.Value}' cannot be paused.");
        if (s.CurrentPeriodEndsAt is { } end && end - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing date.");
        var r = await Transition(id, () => CallA<SubscriptionResponse, PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id, Body = new PauseRequest() }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Msg(b) : null),
            x => x.State == SubscriptionState.OnHold, "pausing the subscription", t);
        return await ToDtoAsync(r.Subscription!, t);
    }, ct);

    public Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct) => Bounded(async t =>
    {
        var s = await OwnedAsync(userName, id, t);
        if (s.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"Only a paused subscription can be resumed (state is '{s.State?.Value}').");
        var r = await Transition(id, () => ResumeCall(id, t), x => Is(x.State, SubscriptionState.Active, SubscriptionState.Trialing), "resuming the subscription", t);
        return await ToDtoAsync(r.Subscription!, t);
    }, ct);

    private Task<SubscriptionResponse> ResumeCall(int id, CancellationToken t) =>
        CallA<SubscriptionResponse, ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Msg(b) : null);

    public Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct) => Bounded(async t =>
    {
        var s = await OwnedAsync(userName, id, t);
        if (s.State == SubscriptionState.Canceled)
            throw new BillingException(409, "The subscription is already cancelled.");
        var r = await Transition(id, () => CallA<SubscriptionResponse, CancelSubscriptionError>(
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                { SubscriptionId = id, Body = new CancellationRequest { Subscription = new CancellationOptions() } }, NoRetry, t),
            _ => null),
            x => x.State == SubscriptionState.Canceled, "cancelling the subscription", t);
        return await ToDtoAsync(r.Subscription!, t);
    }, ct);

    private Task<SubscriptionResponse> ReactivateCall(int id, bool resume, CancellationToken t) =>
        CallA<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = resume ? Resume.Bool(true) : null, PreserveBalance = true },
            }, NoRetry, t),
            e => e.TryGetErrorListResponse1(out var b) ? Msg(b) : null);

    public Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct) => Bounded(async t =>
    {
        var s = await OwnedAsync(userName, id, t);
        if (!Is(s.State, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
            throw new BillingException(409, $"Only a cancelled subscription can be restarted (state is '{s.State?.Value}').");
        var r = await Transition(id, () => ReactivateCall(id, true, t),
            x => Is(x.State, SubscriptionState.Active, SubscriptionState.Trialing), "restarting the subscription", t);
        return await ToDtoAsync(r.Subscription!, t);
    }, ct);

    // --- switch

    public Task<SubscriptionDto> SwitchAsync(string userName, int id, string? planHandle, CancellationToken ct) => Bounded(async t =>
    {
        var s = await OwnedAsync(userName, id, t);
        var plan = await RequireOfferedAsync(planHandle, "planHandle", t);
        var oldHandle = s.Product?.Handle;
        if (oldHandle == plan.Handle)
            throw new BillingException(409, "The subscription is already on this plan.");
        if (await _db.SubscriptionClaims.AsNoTracking().AnyAsync(c => c.UserName == userName && c.PlanHandle == plan.Handle, t))
            throw new BillingException(409, "You already hold a subscription to that plan.");

        bool Done(Subscription x) => Is(x.State, SubscriptionState.Active, SubscriptionState.Trialing) && x.Product?.Handle == plan.Handle;

        if (Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.OnHold))
        {
            if (s.State == SubscriptionState.OnHold)
                await Transition(id, () => ResumeCall(id, t), x => x.State != SubscriptionState.OnHold, "resuming the subscription", t);
            await MigrateAsync(id, plan.Handle, Done, t);
        }
        else if (Is(s.State, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
        {
            // a cancelled subscription cannot be migrated: change its product, then reactivate it on the new plan
            try
            {
                await Transition(id, () => UpdateCall(id, new UpdateSubscription { ProductHandle = plan.Handle }, t),
                    x => x.Product?.Handle == plan.Handle, "changing the subscription's plan", t);
                await Transition(id, () => ReactivateCall(id, false, t), Done, "reactivating on the new plan", t);
            }
            catch (BillingException e) when (e.StatusCode == 422)
            {
                // product change refused while cancelled: reactivate as-is, then migrate
                if (!Is((await ReadSubscriptionAsync(id, t)).State, SubscriptionState.Active, SubscriptionState.Trialing))
                    await Transition(id, () => ReactivateCall(id, true, t),
                        x => Is(x.State, SubscriptionState.Active, SubscriptionState.Trialing), "restarting the subscription", t);
                if (!Done(await ReadSubscriptionAsync(id, t)))
                    await MigrateAsync(id, plan.Handle, Done, t);
            }
        }
        else
        {
            throw new BillingException(409, $"A subscription in state '{s.State?.Value}' cannot be switched right now.");
        }

        var fresh = await ReadSubscriptionAsync(id, t);
        if (!Done(fresh))
            throw new BillingException(502, "The billing system did not put the subscription on the new plan.");

        // the claim follows the subscription to its new plan
        try
        {
            if (oldHandle != null)
            {
                var old = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.UserName == userName && c.PlanHandle == oldHandle, t);
                if (old != null) _db.SubscriptionClaims.Remove(old);
            }
            _db.SubscriptionClaims.Add(new MaxioSubscriptionClaim { UserName = userName, PlanHandle = plan.Handle, SubscriptionId = id });
            await _db.SaveChangesAsync(t);
        }
        catch (Exception e) when (IsConflict(e)) { _db.ChangeTracker.Clear(); }
        return await ToDtoAsync(fresh, t);
    }, ct);

    private Task<SubscriptionResponse> MigrateAsync(int id, string handle, Func<Subscription, bool> done, CancellationToken t) =>
        Transition(id, () => CallA<SubscriptionResponse, MigrateSubscriptionProductError>(
            () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = handle } },
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Msg(b) : null),
            done, "switching the plan", t);

    private Task<SubscriptionResponse> UpdateCall(int id, UpdateSubscription body, CancellationToken t) =>
        CallA<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                { SubscriptionId = id, Body = new UpdateSubscriptionRequest { Subscription = body } }, NoRetry, t),
            e => e.TryGetErrorListResponse1(out var b) ? Msg(b) : null);

    // --- usage for a day

    public Task<UsageResponse> UsageAsync(string userName, int id, string? date, CancellationToken ct) => Bounded(async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");
        await OwnedAsync(userName, id, t);

        var comps = await CallB(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var truncated = false;
        var outList = new List<ComponentUsageDto>();
        foreach (var c in comps.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent))
        {
            var recs = new List<UsageRecordDto>();
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var p1 = page;
                var batch = await CallB(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p1,
                    PerPage = PerPage,
                }, cancellationToken: t));
                foreach (var u in batch.Select(b => b.Usage).Where(u => u?.CreatedAt != null))
                {
                    if (DateOnly.FromDateTime(u!.CreatedAt!.Value.Date) != day) continue;
                    recs.Add(new UsageRecordDto(u.Id, QuantityOf(u.Quantity), u.Memo, u.CreatedAt));
                }
                if (batch.Count < PerPage) break;
            }
            outList.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.ComponentHandle, c.Name, c.UnitName, recs.Sum(r => r.Quantity), recs));
        }
        return new UsageResponse(id, date!, outList, truncated);
    }, ct);

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ staff

    private static string Slug(string name) => Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, int? brandId, string? description, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice is required and must be a positive amount with at most 2 decimals.");
        if (brandId is null) throw new BillingException(400, "brandId is required.");
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        var brands = await BrandsAsync(t);
        if (!brands.TryGetValue(brandId.Value, out var brandName))
            throw new BillingException(422, $"brandId {brandId} is not a brand in the catalog.");

        var familyId = await EnsureFamilyAsync(brandId.Value, brandName, t);

        try
        {
            _db.PlanClaims.Add(new MaxioPlanClaim { PlanHandle = handle });
            await _db.SaveChangesAsync(t); // claim, before the SDK call
        }
        catch (Exception e) when (IsConflict(e))
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, "A plan with this name already exists.");
        }

        var req = new CreateProductRequest
        {
            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name.Trim(),
                    Description = string.IsNullOrWhiteSpace(description) ? name.Trim() : description.Trim(),
                    Handle = handle,
                    PriceInCents = (long)decimal.Round(monthlyPrice.Value * 100m),
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    RequireCreditCard = false,
                }
            }
        };
        try
        {
            var created = await Settled(
                () => CallA<ProductResponse, CreateProductError>(
                    () => _client.Products.CreateProduct(req, cancellationToken: t),
                    e => e.TryGetErrorListResponse1(out var b) ? Msg(b) : null),
                async () => await TryReadProductByHandleAsync(handle, t), "creating the plan");
            return ToDto(created.Product!, brands);
        }
        catch (BillingException e) when (e.StatusCode != 504)
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.PlanClaims.FirstOrDefaultAsync(c => c.PlanHandle == handle);
            if (claim != null) { _db.PlanClaims.Remove(claim); await _db.SaveChangesAsync(); }
            throw;
        }
    }, ct);

    private async Task<ProductResponse?> TryReadProductByHandleAsync(string handle, CancellationToken ct)
    {
        try { return await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct); }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<int> EnsureFamilyAsync(int brandId, string brandName, CancellationToken ct)
    {
        var handle = BrandFamilyPrefix + brandId.ToString(CultureInfo.InvariantCulture);
        async Task<int?> Find() =>
            (await CallB(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct)))
            .Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;

        if (await Find() is int existing) return existing;
        try
        {
            var r = await CallA<ProductFamilyResponse, CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? Msg(b) : null);
            if (r.ProductFamily?.Id is int id) return id;
        }
        catch (BillingException e) when (e.StatusCode == 422) { /* created concurrently: look it up again */ }
        return await Find() ?? throw new BillingException(502, "The brand's product family could not be created.");
    }

    public Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency is required and must be a 3-letter code.");
        if (price is null || price <= 0) throw new BillingException(400, "price is required and must be positive.");
        var code = currency.Trim().ToUpperInvariant();

        var brands = await BrandsAsync(t);
        Product product;
        try { product = (await CallB(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t))).Product!; }
        catch (BillingException e) when (e.StatusCode == 404) { throw new BillingException(404, "Plan not found."); }
        if (!IsOffered(product, brands)) throw new BillingException(404, "Plan not found.");
        if (product.DefaultProductPricePointId is not int pricePointId)
            throw new BillingException(422, "The plan has no price point to add a currency price to.");

        var site = await GetSiteAsync(t, refresh: true);
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the shop's main currency; its price is the plan's monthly price.");
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(422, $"{code} is not a currency enabled for this shop.");

        try
        {
            _db.CurrencyPriceClaims.Add(new MaxioCurrencyPriceClaim { ProductId = planId, Currency = code });
            await _db.SaveChangesAsync(t); // claim, before the SDK call
        }
        catch (Exception e) when (IsConflict(e))
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, $"The plan already has a {code} price.");
        }

        try
        {
            var whole = (int)decimal.Truncate(price.Value);
            var create = new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = whole, Role = CurrencyPriceRole.Baseline }]
                }
            };
            var res = await Settled(
                () => CallA<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(create, cancellationToken: t),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? MsgMap(b) : null),
                async () =>
                {
                    var pp = await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                    {
                        ProductId = ProductIdModel.Int(planId),
                        PricePointId = PricePointIdModel.Int(pricePointId),
                        CurrencyPrices = true,
                    }, cancellationToken: t);
                    return pp.PricePoint?.CurrencyPrices?.Any(c => c.Currency == code) == true
                        ? new CurrencyPricesResponse { CurrencyPrices = pp.PricePoint.CurrencyPrices } : null;
                }, "adding the currency price");

            var created = res.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            if (created?.Id is int cid && decimal.Truncate(price.Value) != price.Value)
            {
                // the create call takes whole numbers only: set the fractional price with an update
                var upd = await CallA<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = cid, Price = (double)price.Value }] }
                    }, NoRetry, t),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? MsgMap(b) : null);
                created = upd.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) ?? created;
            }
            return new CurrencyPriceDto(planId, code, created?.Price is double p ? (decimal)p : price.Value);
        }
        catch (BillingException e) when (e.StatusCode != 504)
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.CurrencyPriceClaims.FirstOrDefaultAsync(c => c.ProductId == planId && c.Currency == code);
            if (claim != null) { _db.CurrencyPriceClaims.Remove(claim); await _db.SaveChangesAsync(); }
            throw;
        }
    }, ct);

    public Task<SubscriptionDto> SetNextBillingDateAsync(int subscriptionId, string? date, CancellationToken ct) => Bounded(async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(422, "The next billing date must be in the future.");

        Subscription s;
        try { s = await ReadSubscriptionAsync(subscriptionId, t); }
        catch (BillingException e) when (e.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409, $"The billing date of a subscription in state '{s.State?.Value}' cannot be changed.");

        // keep the time of day and zone of the current renewal so the date is not shifted
        var basis = s.CurrentPeriodEndsAt ?? DateTimeOffset.UtcNow;
        var target = new DateTimeOffset(day.ToDateTime(TimeOnly.FromTimeSpan(basis.TimeOfDay)), basis.Offset);

        await Transition(subscriptionId, () => UpdateCall(subscriptionId, new UpdateSubscription { NextBillingAt = target }, t),
            x => x.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.Date) == day, "setting the next billing date", t);
        var fresh = await ReadSubscriptionAsync(subscriptionId, t);
        if (fresh.CurrentPeriodEndsAt is not { } end || DateOnly.FromDateTime(end.Date) != day)
            throw new BillingException(502, "The billing system did not apply the next billing date.");
        _log.LogInformation("Next billing date of subscription {Id} set to {Date}", subscriptionId, date);
        return await ToDtoAsync(fresh, t);
    }, ct);
}
