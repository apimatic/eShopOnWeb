using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Hooks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All calls to Maxio (the billing system of record). Every request shares one 60 s budget; the caller's identity is
/// the JWT user name, which is stored in Maxio as the customer reference.
/// </summary>
public sealed class MaxioBillingService : IDisposable
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(90);
    private const int PerPage = 200;

    private static Site? _site; // the Maxio site never changes while the process runs

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _log;
    private CancellationTokenSource? _budget;
    private CancellationToken _callerCt;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _log = log;
    }

    public void Dispose() => _budget?.Dispose();

    private CancellationToken Begin(CancellationToken callerCt)
    {
        _callerCt = callerCt;
        _budget?.Dispose();
        _budget = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        _budget.CancelAfter(Budget);
        return _budget.Token;
    }

    // ------------------------------------------------------------------ Maxio call plumbing

    private async Task<T> Call<T>(string op, CancellationToken ct, Func<RequestOptions, CancellationToken, Task<T>> call, int? maxRetries = null)
    {
        string? errorBody = null;
        var options = new RequestOptions
        {
            MaxRetries = maxRetries,
            Hooks = new[]
            {
                SdkHook.OnResponse(async (res, _, c) =>
                {
                    if (!res.IsSuccessStatusCode && res.Content != null)
                    {
                        await res.Content.LoadIntoBufferAsync();
                        errorBody = await res.Content.ReadAsStringAsync(c);
                    }
                })
            }
        };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = await call(options, ct);
            _log.LogInformation("Maxio {Operation} succeeded in {Elapsed} ms", op, sw.ElapsedMilliseconds);
            return result;
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _log.LogError(ex, "Maxio {Operation} returned an unreadable body (HTTP {Status})", op, status);
            if (status >= 200 && status < 300)
                throw new BillingException(502, "Billing system answered with a response that could not be read.", true, ex);
            throw Map(op, status, errorBody, ex);
        }
        catch (ApiException ex)
        {
            throw Map(op, (int)ex.StatusCode, errorBody, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError(ex, "Maxio {Operation} timed out", op);
            throw new BillingException(502, "Billing system did not answer in time.", true, ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio {Operation} connection failure", op);
            throw new BillingException(502, "Billing system is unreachable.", true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or were not applied");
            throw new BillingException(502, "Billing system is unavailable.", false, ex);
        }
        catch (OperationCanceledException ex) when (!_callerCt.IsCancellationRequested)
        {
            _log.LogError(ex, "Maxio {Operation} exceeded the request budget", op);
            throw new BillingException(504, "Billing request took too long.", true, ex);
        }
    }

    private BillingException Map(string op, int status, string? body, Exception ex)
    {
        var reason = ExtractReason(body);
        _log.LogWarning("Maxio {Operation} answered HTTP {Status}: {Reason}", op, status, reason);
        if (status >= 500) return new BillingException(502, "Billing system failed to process the request.", true, ex);
        if (status is 401 or 403) return new BillingException(502, "Billing system is unavailable.", false, ex);
        if (status == 429) return new BillingException(503, "Billing system is busy; try again shortly.", false, ex);
        if (status == 404) return new BillingException(404, $"Not found in the billing system. {reason}".Trim(), false, ex);
        return new BillingException(status, $"The billing system refused the request. {reason}".Trim(), false, ex);
    }

    private static string ExtractReason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var parts = new List<string>();
            void Walk(JsonElement e)
            {
                switch (e.ValueKind)
                {
                    case JsonValueKind.String: parts.Add(e.GetString()!); break;
                    case JsonValueKind.Array: foreach (var i in e.EnumerateArray()) Walk(i); break;
                    case JsonValueKind.Object:
                        foreach (var p in e.EnumerateObject())
                        {
                            if (p.Value.ValueKind == JsonValueKind.Object || p.Value.ValueKind == JsonValueKind.Array) Walk(p.Value);
                            else if (p.Value.ValueKind == JsonValueKind.String) parts.Add($"{p.Name}: {p.Value.GetString()}");
                        }
                        break;
                }
            }
            Walk(doc.RootElement);
            if (parts.Count > 0) return string.Join("; ", parts.Distinct());
        }
        catch (JsonException) { }
        return body.Length > 300 ? body[..300] : body;
    }

    /// <summary>A write that may have reached Maxio: when the outcome is unknown, re-read and settle before returning.</summary>
    private async Task<T> Write<T>(string op, CancellationToken ct, Func<RequestOptions, CancellationToken, Task<T>> call,
        Func<CancellationToken, Task<T?>> settle, int? maxRetries = 0) where T : class
    {
        try
        {
            return await Call(op, ct, call, maxRetries);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            using var settleCts = CancellationTokenSource.CreateLinkedTokenSource(_callerCt);
            settleCts.CancelAfter(TimeSpan.FromSeconds(20));
            T? found;
            try { found = await settle(settleCts.Token); }
            catch (Exception settleEx)
            {
                _log.LogError(settleEx, "Maxio {Operation}: outcome unknown and could not be re-read", op);
                throw new BillingException(502, "The billing system's answer was lost and the outcome could not be confirmed. Check the subscription before retrying.", true, ex);
            }
            if (found != null) return found;
            throw new BillingException(502, "The billing system did not complete the request; nothing was changed. Try again.", false, ex);
        }
    }

    private async Task<T?> NullOn404<T>(Func<Task<T>> read) where T : class
    {
        try { return await read(); }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    // ------------------------------------------------------------------ site, claims

    private async Task<Site> GetSite(CancellationToken ct)
    {
        if (_site != null) return _site;
        var r = await Call("ReadSite", ct, (o, c) => _client.Sites.ReadSite(o, c));
        return _site = r.Site;
    }

    private async Task<bool> TryClaim(string key, string? maxioId, CancellationToken ct)
    {
        var claim = new MaxioClaim { ClaimKey = key, MaxioId = maxioId, State = "Pending" };
        _db.MaxioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException) // the store refused the duplicate key (the in-memory store raises ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task ReleaseClaim(string key)
    {
        var c = await _db.MaxioClaims.FindAsync(new object[] { key }, CancellationToken.None);
        if (c == null) return;
        _db.MaxioClaims.Remove(c);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task SetClaim(string key, string? maxioId, string state)
    {
        var c = await _db.MaxioClaims.FindAsync(new object[] { key }, CancellationToken.None);
        if (c == null) return;
        c.MaxioId = maxioId ?? c.MaxioId;
        c.State = state;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static string Key(string kind, params string[] parts) =>
        kind + ":" + string.Join(":", parts.Select(p => p.Trim().ToLowerInvariant()));

    // ------------------------------------------------------------------ plans

    private sealed record Offered(Product Product, string Brand);

    private async Task<(List<Offered> Plans, bool Complete)> OfferedPlans(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var families = await Call("ListProductFamilies", ct, (o, c) => _client.ProductFamilies.ListProductFamilies(
            new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), o, c));
        var plans = new List<Offered>();
        var complete = true;
        foreach (var brand in brands)
        {
            var family = families.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.ArchivedAt == null && f.Id != null &&
                string.Equals(f.Name, brand.Brand, StringComparison.OrdinalIgnoreCase));
            if (family == null) continue;
            var page = 1;
            while (true)
            {
                if (page > 50) { complete = false; break; }
                var familyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture);
                var p = page;
                var items = await Call("ListProductsForProductFamily", ct, (o, c) => _client.ProductFamilies.ListProductsForProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest { ProductFamilyId = familyId, Page = p, PerPage = PerPage }, o, c));
                foreach (var i in items)
                    if (i.Product.ArchivedAt == null && i.Product.Handle != null && i.Product.Id != null)
                        plans.Add(new Offered(i.Product, brand.Brand));
                if (items.Count < PerPage) break;
                page++;
            }
        }
        return (plans, complete);
    }

    private static PlanDto ToDto(Offered o) => new()
    {
        PlanId = o.Product.Id!.Value,
        Handle = o.Product.Handle!,
        Name = o.Product.Name ?? o.Product.Handle!,
        MonthlyPrice = (o.Product.PriceInCents ?? 0) / 100m,
        Brand = o.Brand
    };

    private async Task<Offered> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw BillingException.BadRequest("planHandle is required.");
        var (plans, _) = await OfferedPlans(ct);
        return plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw BillingException.NotFound($"'{handle}' is not a plan on offer.");
    }

    public async Task<PlanListDto> ListPlansAsync(CancellationToken callerCt)
    {
        var ct = Begin(callerCt);
        var (plans, complete) = await OfferedPlans(ct);
        return new PlanListDto { Plans = plans.Select(ToDto).ToList(), Complete = complete };
    }

    // ------------------------------------------------------------------ customer & subscribe

    private async Task<Customer> EnsureCustomer(string user, CancellationToken ct)
    {
        var existing = await FindCustomer(user, ct);
        if (existing != null) return existing;

        var key = Key("customer", user);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (await TryClaim(key, null, ct)) break;
            // another request is creating this customer: wait for it, or take over a stale claim
            await Task.Delay(1500, ct);
            existing = await FindCustomer(user, ct);
            if (existing != null) return existing;
            var claim = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
            if (claim != null && DateTimeOffset.UtcNow - claim.CreatedAt > StaleClaim) await ReleaseClaim(key);
            else if (attempt == 1) throw BillingException.Conflict("Your account is still being set up with the billing system; try again shortly.");
        }

        var identity = await _users.FindByNameAsync(user);
        var email = identity?.Email ?? (user.Contains('@') ? user : null);
        if (string.IsNullOrWhiteSpace(email))
        {
            await ReleaseClaim(key);
            throw BillingException.BadRequest("Your account has no email address, which the billing system requires.");
        }
        var first = email.Split('@')[0];
        try
        {
            var created = await Write("CreateCustomer", ct,
                (o, c) => _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = user }
                    }
                }, o, c),
                async c => { var f = await FindCustomer(user, c); return f == null ? null : new CustomerResponse { Customer = f }; });
            await ReleaseClaim(key); // Maxio now holds the customer; the reference lookup is the source of truth
            return created.Customer;
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaim(key);
            throw;
        }
        catch (BillingException)
        {
            await SetClaim(key, null, "Unknown");
            throw;
        }
    }

    private async Task<Customer?> FindCustomer(string user, CancellationToken ct)
    {
        var r = await NullOn404(() => Call("ReadCustomerByReference", ct, (o, c) => _client.Customers.ReadCustomerByReference(
            new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = user }, o, c)));
        return r?.Customer;
    }

    /// <summary>True when the customer already holds a live (not cancelled / expired) subscription to the plan in Maxio.</summary>
    private async Task<bool> HoldsPlan(int customerId, string handle, int? exceptSubscriptionId, CancellationToken ct)
    {
        var subs = await Call("ListCustomerSubscriptions", ct, (o, c) => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, o, c));
        return subs.Select(x => x.Subscription).Any(x => x != null && x.Id != exceptSubscriptionId &&
            string.Equals(x.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase) &&
            x.State != SubscriptionState.Canceled && x.State != SubscriptionState.Expired);
    }

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken callerCt)
    {
        var ct = Begin(callerCt);
        var plan = await RequireOfferedPlan(planHandle, ct);
        var handle = plan.Product.Handle!;
        var site = await GetSite(ct);
        var customer = await EnsureCustomer(user, ct);

        if (customer.Id != null && await HoldsPlan(customer.Id.Value, handle, null, ct))
            throw BillingException.Conflict("You already hold a subscription to this plan; restart or switch it instead.");
        var key = Key("sub", user, handle);
        var token = Guid.NewGuid().ToString("N");
        if (!await TryClaim(key, token, ct))
        {
            var held = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
            if (held != null && held.State is "Pending" or "Unknown" && held.MaxioId != null)
            {
                // settle the earlier attempt by its reference
                var found = await NullOn404(() => Call("FindSubscription", ct, (o, c) => _client.Subscriptions.FindSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = held.MaxioId }, o, c)));
                if (found?.Subscription?.Id != null)
                {
                    await SetClaim(key, null, "Done");
                    throw BillingException.Conflict($"You already hold subscription {found.Subscription.Id} to this plan.");
                }
                if (DateTimeOffset.UtcNow - held.CreatedAt > StaleClaim)
                {
                    await ReleaseClaim(key);
                    if (await TryClaim(key, token, ct)) goto claimed;
                }
                throw BillingException.Conflict("A subscription to this plan is already being started.");
            }
            throw BillingException.Conflict("You already hold a subscription to this plan; restart or switch it instead.");
        }
    claimed:
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        try
        {
            var created = await Write("CreateSubscription", ct,
                (o, c) => _client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customer.Id,
                            PaymentCollectionMethod = method,
                            Reference = token
                        }
                    }
                }, o, c),
                async c => await NullOn404(() => Call("FindSubscription", c, (o, cc) => _client.Subscriptions.FindSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = token }, o, cc))));
            await SetClaim(key, null, "Done");
            return await ToDto(created.Subscription!, site, ct);
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaim(key);
            throw;
        }
        catch (BillingException)
        {
            await SetClaim(key, token, "Unknown");
            throw;
        }
    }

    // ------------------------------------------------------------------ reading a subscription

    private async Task<Subscription> LoadOwned(string user, int id, CancellationToken ct)
    {
        var r = await Call("ReadSubscription", ct, (o, c) => _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, o, c));
        var sub = r.Subscription;
        if (sub == null || !string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw BillingException.NotFound("Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct) =>
        (await Call("ReadSubscription", ct, (o, c) => _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, o, c))).Subscription
        ?? throw new BillingException(502, "Billing system returned no subscription.");

    private async Task<SubscriptionDto> ToDto(Subscription s, Site site, CancellationToken ct, string? note = null)
    {
        var (paid, reason) = await IsPaid(s, site, ct);
        return new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            State = s.State?.Value,
            Paid = paid,
            PaidReason = reason,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            NextBillingAt = s.NextAssessmentAt,
            Note = note
        };
    }

    /// <summary>paid = the shopper owes nothing: zero balance, not in a payment-problem state, and no open invoice with an amount due.</summary>
    private async Task<(bool, string)> IsPaid(Subscription s, Site site, CancellationToken ct)
    {
        if (s.BalanceInCents == null) return (false, "balance unknown");
        if (s.BalanceInCents != 0) return (false, "an outstanding balance is owed");
        if (s.State == SubscriptionState.PastDue || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.SoftFailure)
            return (false, "payment is overdue");
        if (site.RelationshipInvoicingEnabled == true && s.Id != null)
        {
            for (var page = 1; ; page++)
            {
                if (page > 10) return (false, "invoice list incomplete");
                var p = page;
                var r = await Call("ListInvoices", ct, (o, c) => _client.Invoices.ListInvoices(
                    new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest { SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = p, PerPage = PerPage }, o, c));
                foreach (var inv in r.Invoices)
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                        return (false, "an open invoice is awaiting payment");
                if (r.Invoices.Count < PerPage) break;
            }
        }
        return (true, "nothing owed");
    }

    public async Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken callerCt)
    {
        var ct = Begin(callerCt);
        var sub = await LoadOwned(user, id, ct);
        return await ToDto(sub, await GetSite(ct), ct);
    }

    // ------------------------------------------------------------------ status changes

    private static bool IsActive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    public async Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken callerCt)
    {
        var ct = Begin(callerCt);
        var sub = await LoadOwned(user, id, ct);
        if (!IsActive(sub)) throw BillingException.Conflict($"A subscription in state '{sub.State?.Value}' cannot be paused; only active or trialing ones can.");
        var r = await Write("PauseSubscription", ct,
            (o, c) => _client.SubscriptionStatus.PauseSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, o, c),
            async c => { var s = await ReadSub(id, c); return s.State == SubscriptionState.OnHold ? new SubscriptionResponse { Subscription = s } : null; });
        return await ToDto(r.Subscription!, await GetSite(ct), ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken callerCt)
    {
        var ct = Begin(callerCt);
        var sub = await LoadOwned(user, id, ct);
        if (sub.State != SubscriptionState.OnHold) throw BillingException.Conflict($"Only a paused subscription can be resumed; this one is '{sub.State?.Value}'.");
        var r = await Write("ResumeSubscription", ct,
            (o, c) => _client.SubscriptionStatus.ResumeSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, o, c),
            async c => { var s = await ReadSub(id, c); return s.State != SubscriptionState.OnHold ? new SubscriptionResponse { Subscription = s } : null; });
        return await ToDto(r.Subscription!, await GetSite(ct), ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken callerCt)
    {
        var ct = Begin(callerCt);
        var sub = await LoadOwned(user, id, ct);
        if (sub.State == SubscriptionState.Canceled) throw BillingException.Conflict("The subscription is already cancelled.");
        var r = await Write("CancelSubscription", ct,
            (o, c) => _client.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, o, c),
            async c => { var s = await ReadSub(id, c); return s.State == SubscriptionState.Canceled ? new SubscriptionResponse { Subscription = s } : null; });
        return await ToDto(r.Subscription!, await GetSite(ct), ct,
            "Cancelled immediately. Any balance still owed is not collected by cancelling; 'paid' reflects it.");
    }

    public async Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken callerCt)
    {
        var ct = Begin(callerCt);
        var sub = await LoadOwned(user, id, ct);
        if (sub.State != SubscriptionState.Canceled) throw BillingException.Conflict($"Only a cancelled subscription can be restarted; this one is '{sub.State?.Value}'.");
        var r = await Write("ReactivateSubscription", ct,
            (o, c) => _client.SubscriptionStatus.ReactivateSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) }
            }, o, c),
            async c => { var s = await ReadSub(id, c); return s.State != SubscriptionState.Canceled ? new SubscriptionResponse { Subscription = s } : null; });
        return await ToDto(r.Subscription!, await GetSite(ct), ct);
    }

    // ------------------------------------------------------------------ switch plan

    public async Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken callerCt)
    {
        var ct = Begin(callerCt);
        var sub = await LoadOwned(user, id, ct);
        var plan = await RequireOfferedPlan(planHandle, ct);
        var target = plan.Product.Handle!;
        if (string.Equals(sub.Product?.Handle, target, StringComparison.OrdinalIgnoreCase))
            throw BillingException.Conflict("The subscription is already on that plan.");

        if (sub.Customer?.Id != null && await HoldsPlan(sub.Customer.Id.Value, target, id, ct))
            throw BillingException.Conflict("You already hold a subscription to that plan.");
        var targetKey = Key("sub", user, target);
        if (!await TryClaim(targetKey, null, ct))
            throw BillingException.Conflict("You already hold (or are starting) a subscription to that plan.");

        Func<CancellationToken, Task<SubscriptionResponse?>> landed = async c =>
        {
            var s = await ReadSub(id, c);
            return string.Equals(s.Product?.Handle, target, StringComparison.OrdinalIgnoreCase) ? new SubscriptionResponse { Subscription = s } : null;
        };
        try
        {
            SubscriptionResponse r;
            if (IsActive(sub))
            {
                r = await Write("MigrateSubscriptionProduct", ct,
                    (o, c) => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target } }
                    }, o, c), landed);
            }
            else
            {
                // Migration is only accepted for active/trialing subscriptions; for the others change the product directly.
                r = await Write("UpdateSubscription", ct,
                    (o, c) => _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } }
                    }, o, c), landed);
            }

            var after = await ReadSub(id, ct);
            if (!string.Equals(after.Product?.Handle, target, StringComparison.OrdinalIgnoreCase))
                throw BillingException.Conflict("The billing system accepted the request but the subscription is not on the new plan.");
            await SetClaim(targetKey, null, "Done");
            if (sub.Product?.Handle != null) await ReleaseClaim(Key("sub", user, sub.Product.Handle));
            return await ToDto(after, await GetSite(ct), ct,
                after.State == SubscriptionState.Canceled ? "Now on the new plan; the subscription is still cancelled, restart it to resume billing." : null);
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaim(targetKey);
            throw;
        }
        catch (BillingException)
        {
            await SetClaim(targetKey, null, "Unknown");
            throw;
        }
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageForDayDto> UsageAsync(string user, int id, string? dateText, CancellationToken callerCt)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date must be a real calendar date formatted yyyy-MM-dd.");
        var ct = Begin(callerCt);
        await LoadOwned(user, id, ct);

        var comps = await Call("ListSubscriptionComponents", ct, (o, c) => _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, o, c));
        var result = new UsageForDayDto { Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var since = new DateTimeOffset(day.Date, TimeSpan.Zero);
        var until = since.AddDays(1);

        foreach (var comp in comps.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var dto = new ComponentUsageDto { ComponentId = comp!.ComponentId!.Value, Handle = comp.ComponentHandle, Name = comp.Name };
            for (var page = 1; ; page++)
            {
                if (page > 100) { dto.Complete = false; result.Complete = false; break; }
                var p = page;
                var usages = await Call("ListUsages", ct, (o, c) => _client.SubscriptionComponents.ListUsages(
                    new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = comp.ComponentId.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = PerPage
                    }, o, c));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // the query bounds are inclusive midnights: keep only usage stamped on the requested site-local day
                    if (u.CreatedAt == null || u.CreatedAt.Value.Date != day.Date) continue;
                    var qty = ParseQuantity(u.Quantity, out var ok);
                    if (!ok) { dto.Complete = false; result.Complete = false; }
                    dto.Entries.Add(new UsageEntryDto { Id = u.Id, CreatedAt = u.CreatedAt, Quantity = qty, Memo = u.Memo });
                    dto.Quantity += qty;
                }
                if (usages.Count < PerPage) break;
            }
            result.Components.Add(dto);
        }
        return result;
    }

    private static decimal ParseQuantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q, out bool ok)
    {
        ok = true;
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        ok = false;
        return 0;
    }

    // ------------------------------------------------------------------ staff: plans

    private static string Slug(string s) => Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken callerCt)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw BillingException.BadRequest("name is required.");
        if (request.MonthlyPrice <= 0 || decimal.Round(request.MonthlyPrice, 2) != request.MonthlyPrice)
            throw BillingException.BadRequest("monthlyPrice must be greater than zero with at most two decimals.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw BillingException.BadRequest("brand is required.");
        var name = request.Name.Trim();
        var handleSlug = Slug(name);
        if (handleSlug.Length == 0) throw BillingException.BadRequest("name must contain letters or digits.");

        var ct = Begin(callerCt);
        var brand = (await _brands.ListAsync(ct)).FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw BillingException.BadRequest($"'{request.Brand}' is not a brand in the shop's catalog.");

        var family = await ResolveFamily(brand, ct);
        var planKey = Key("plan", brand.Id.ToString(CultureInfo.InvariantCulture), name);
        if (!await TryClaim(planKey, null, ct)) throw BillingException.Conflict($"A plan named '{name}' already exists for brand '{brand.Brand}'.");

        try
        {
            var familyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture);
            var created = await Write("CreateProduct", ct,
                (o, c) => _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = handleSlug,
                            Description = $"{name} ({brand.Brand})",
                            PriceInCents = (long)decimal.Round(request.MonthlyPrice * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month
                        }
                    }
                }, o, c),
                async c => await NullOn404(() => Call("ReadProductByHandle", c, (o, cc) => _client.Products.ReadProductByHandle(
                    new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handleSlug }, o, cc))));
            await SetClaim(planKey, created.Product.Id?.ToString(CultureInfo.InvariantCulture), "Done");
            return ToDto(new Offered(created.Product, brand.Brand));
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaim(planKey);
            throw;
        }
        catch (BillingException)
        {
            await SetClaim(planKey, null, "Unknown");
            throw;
        }
    }

    private async Task<ProductFamily> ResolveFamily(CatalogBrand brand, CancellationToken ct)
    {
        async Task<ProductFamily?> Find(CancellationToken c)
        {
            var all = await Call("ListProductFamilies", c, (o, cc) => _client.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), o, cc));
            return all.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Id != null && f.ArchivedAt == null &&
                string.Equals(f.Name, brand.Brand, StringComparison.OrdinalIgnoreCase));
        }

        var existing = await Find(ct);
        if (existing != null) return existing;

        var key = Key("family", brand.Id.ToString(CultureInfo.InvariantCulture));
        if (!await TryClaim(key, null, ct))
        {
            await Task.Delay(1500, ct);
            existing = await Find(ct);
            if (existing != null) return existing;
            var claim = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
            if (claim != null && DateTimeOffset.UtcNow - claim.CreatedAt > StaleClaim) { await ReleaseClaim(key); return await ResolveFamily(brand, ct); }
            throw BillingException.Conflict("The brand's product family is being created; try again shortly.");
        }
        try
        {
            var r = await Write("CreateProductFamily", ct,
                (o, c) => _client.ProductFamilies.CreateProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand } }
                }, o, c),
                async c => { var f = await Find(c); return f == null ? null : new ProductFamilyResponse { ProductFamily = f }; });
            await ReleaseClaim(key); // the family now exists in Maxio, found by name
            return r.ProductFamily!;
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaim(key);
            throw;
        }
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken callerCt)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (currency == null || !Regex.IsMatch(currency, "^[A-Z]{3}$")) throw BillingException.BadRequest("currency must be a three-letter code such as EUR.");
        if (request.Price <= 0) throw BillingException.BadRequest("price must be greater than zero.");
        if (decimal.Truncate(request.Price) != request.Price)
            throw BillingException.BadRequest("price must be a whole number of currency units.");

        var ct = Begin(callerCt);
        var (plans, _) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => p.Product.Id == planId) ?? throw BillingException.NotFound("Plan not found.");
        var pricePointId = plan.Product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");

        async Task<ProductPricePoint?> LoadPoint(CancellationToken c)
        {
            for (var page = 1; page <= 10; page++)
            {
                var p = page;
                var r = await Call("ListProductPricePoints", c, (o, cc) => _client.ProductPricePoints.ListProductPricePoints(
                    new MaxioAdvancedBilling.Requests.ProductPricePoints.ListProductPricePointsRequest
                    {
                        ProductId = planId,
                        CurrencyPrices = true,
                        Page = p,
                        PerPage = PerPage
                    }, o, cc));
                var hit = r.PricePoints.FirstOrDefault(x => x.Id == pricePointId);
                if (hit != null) return hit;
                if (r.PricePoints.Count < PerPage) break;
            }
            return null;
        }

        var point = await LoadPoint(ct) ?? throw new BillingException(502, "The plan's price point was not found in the billing system.");
        var existing = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);

        Func<CancellationToken, Task<CurrencyPricesResponse?>> landed = async c =>
        {
            var pt = await LoadPoint(c);
            var prices = pt?.CurrencyPrices?.Where(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList();
            return prices is { Count: > 0 } && prices.Any(x => (decimal?)x.Price == request.Price)
                ? new CurrencyPricesResponse { CurrencyPrices = prices } : null;
        };

        CurrencyPricesResponse written;
        if (existing?.Id != null)
        {
            written = await Write("UpdateProductCurrencyPrices", ct,
                (o, c) => _client.ProductPricePoints.UpdateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)request.Price } } }
                }, o, c), landed, null);
        }
        else
        {
            written = await Write("CreateProductCurrencyPrices", ct,
                (o, c) => _client.ProductPricePoints.CreateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = currency, Price = (int)request.Price, Role = CurrencyPriceRole.Baseline } }
                    }
                }, o, c), landed);
        }

        var stored = written.CurrencyPrices.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase));
        if (stored?.Price == null || (decimal)stored.Price.Value != request.Price)
            throw new BillingException(502, $"The billing system stored {stored?.Price?.ToString(CultureInfo.InvariantCulture) ?? "no price"} instead of the requested {request.Price}.");
        return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = (decimal)stored.Price.Value };
    }

    // ------------------------------------------------------------------ staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateTime? date, CancellationToken callerCt)
    {
        if (date == null) throw BillingException.BadRequest("date is required (yyyy-MM-dd).");
        var wanted = DateOnly.FromDateTime(date.Value);
        var ct = Begin(callerCt);
        var sub = await ReadSubOr404(id, ct);
        if (!IsActive(sub))
            throw BillingException.Conflict($"A subscription in state '{sub.State?.Value}' is not billed on a date; only active or trialing ones are.");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw BillingException.Conflict("This subscription bills on a calendar snap day, which overrides a next billing date.");
        var anchor = sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt
            ?? throw BillingException.Conflict("The subscription has no billing schedule to move.");
        var target = new DateTimeOffset(wanted.ToDateTime(TimeOnly.FromTimeSpan(anchor.TimeOfDay)), anchor.Offset);
        if (target <= DateTimeOffset.UtcNow) throw BillingException.BadRequest("The next billing date must be in the future.");

        var r = await Write("UpdateSubscription", ct,
            (o, c) => _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
            }, o, c),
            async c => { var s = await ReadSub(id, c); return OnDate(s, wanted) ? new SubscriptionResponse { Subscription = s } : null; }, null);

        var after = await ReadSub(id, ct);
        if (!OnDate(after, wanted))
            throw BillingException.Conflict(
                $"The billing system did not move billing to {wanted:yyyy-MM-dd}: period ends {after.CurrentPeriodEndsAt:O}, next assessment {after.NextAssessmentAt:O}.");
        return await ToDto(after, await GetSite(ct), ct,
            "The subscriber is billed on this date by the billing system; with no payment profile on file the charge arrives as an invoice.");
    }

    private static bool OnDate(Subscription s, DateOnly d) =>
        s.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(s.CurrentPeriodEndsAt.Value.DateTime) == d &&
        s.NextAssessmentAt != null && DateOnly.FromDateTime(s.NextAssessmentAt.Value.DateTime) == d;

    private async Task<Subscription> ReadSubOr404(int id, CancellationToken ct) => await ReadSub(id, ct);
}
