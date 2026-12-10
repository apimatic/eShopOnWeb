using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using SdkRequestOptions = MaxioAdvancedBilling.Core.RequestOptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place that talks to Maxio: bounds every call, translates every Maxio failure into a
/// <see cref="BillingException"/> (4xx with a reason), claims writes before they are sent, and
/// settles unknown outcomes by re-reading Maxio.
/// </summary>
public class MaxioBillingService
{
    private const int MaxPlanPages = 50;
    private const int MaxCustomerPages = 10;
    private const int MaxInvoicePages = 10;
    private const int MaxUsagePages = 20;
    private const int PageSize = 200;
    private static readonly TimeSpan ClaimExpiry = TimeSpan.FromMinutes(2);

    // POSTs that create or transition something are never resent by the SDK.
    private static readonly SdkRequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, MaxioSettings settings, CatalogContext db,
        UserManager<ApplicationUser> users, IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _settings = settings;
        _db = db;
        _users = users;
        _brands = brands;
        _log = log;
    }

    // ------------------------------------------------------------------ plumbing

    private CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.TotalBudgetSeconds));
        return cts;
    }

    private static string Join(IEnumerable<string>? errors) =>
        errors == null || !errors.Any() ? "Maxio refused the request." : "Maxio refused the request: " + string.Join("; ", errors);

    private static BillingException FromStatus(HttpStatusCode status, string? detail)
    {
        var code = (int)status;
        return code switch
        {
            404 => new BillingException(404, detail ?? "Maxio has no such record."),
            401 or 403 => new BillingException(502, "Billing provider is unavailable."),
            429 => new BillingException(503, "Billing provider is busy, try again shortly."),
            >= 400 and < 500 => new BillingException(422, detail ?? $"Maxio refused the request (HTTP {code})."),
            _ => new BillingException(502, "Billing provider failed to answer.")
        };
    }

    /// <summary>
    /// Runs one Maxio call. A refusal becomes a BillingException. When the connection fails after the
    /// call may have landed, <paramref name="settle"/> re-reads Maxio (fresh short budget) before answering.
    /// </summary>
    private async Task<T> Run<T>(Func<Task<T>> call, Func<ApiException, string?>? describe = null,
        Func<CancellationToken, Task<T?>>? settle = null, CancellationToken ct = default) where T : class
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            string? detail = null;
            try { detail = describe?.Invoke(ex); } catch (Exception) { /* detail is best effort */ }
            _log.LogWarning("Maxio refused {Method} {Uri}: HTTP {Status}: {Detail}", ex.Method, ex.RequestUri?.GetLeftPart(UriPartial.Path), (int)ex.StatusCode, detail);
            throw FromStatus(ex.StatusCode, detail);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio call outcome unknown: {Message}", ex.Message);
            if (settle != null)
            {
                try
                {
                    using var fresh = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var found = await settle(fresh.Token);
                    if (found != null) return found;
                }
                catch (Exception settleEx) when (settleEx is SdkException or OperationCanceledException)
                {
                    _log.LogError(settleEx, "Could not settle unknown outcome");
                }
            }
            var status = ex is SdkTimeoutException ? 504 : 502;
            throw new BillingException(status, "The billing provider did not answer; the outcome is unknown, check the subscription before retrying.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials unusable");
            throw new BillingException(502, "Billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing provider took too long to answer.");
        }
    }

    private static string? ListErrors(ApiException ex) => ex switch
    {
        ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var b) ? Join(b?.Errors) : null,
        ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b?.Errors) : null,
        ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b?.Errors) : null,
        ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b?.Errors) : null,
        ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b?.Errors) : null,
        ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b?.Errors) : null,
        ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b?.Errors) : null,
        ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b?.Errors) : null,
        ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out _) ? "Maxio refused the cancellation." : null,
        ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out _) ? "Maxio refused the currency price." : null,
        ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out _) ? "Maxio refused the currency price." : null,
        _ => null
    };

    // ------------------------------------------------------------------ claims

    private async Task<bool> TryClaim(string key)
    {
        var existing = await _db.BillingClaims.FindAsync(key);
        if (existing != null)
        {
            if (DateTimeOffset.UtcNow - existing.CreatedAt < ClaimExpiry) return false;
            _db.BillingClaims.Remove(existing);   // stale in-flight claim: its owner never settled
            try { await _db.SaveChangesAsync(); } catch (DbUpdateException) { _db.ChangeTracker.Clear(); return false; }
        }
        _db.BillingClaims.Add(new BillingClaim { Key = key, CreatedAt = DateTimeOffset.UtcNow });
        try
        {
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            // the primary key refused the second claim
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task Release(string key)
    {
        try
        {
            var existing = await _db.BillingClaims.FindAsync(key);
            if (existing != null)
            {
                _db.BillingClaims.Remove(existing);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not release claim {Key}; it expires on its own", key);
            _db.ChangeTracker.Clear();
        }
    }

    /// <summary>claim -> action -> release (kept when the outcome stays unknown, so it expires on its own).</summary>
    private async Task<T> Claimed<T>(string key, string conflictMessage, Func<Task<T>> action)
    {
        if (!await TryClaim(key)) throw new BillingException(409, conflictMessage);
        var keep = false;
        try
        {
            return await action();
        }
        catch (BillingException ex) when (ex.StatusCode is 502 or 504)
        {
            keep = true;
            throw;
        }
        finally
        {
            if (!keep) await Release(key);
        }
    }

    // ------------------------------------------------------------------ plans

    private static PlanDto ToPlan(Product p) => new(
        p.Id, p.Handle, p.Name, p.Description, p.PriceInCents,
        p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null,
        p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name, !string.IsNullOrWhiteSpace(p.Handle));

    public async Task<PlanListDto> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Budget(ct);
        var plans = new List<PlanDto>();
        var complete = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await Run(() => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: cts.Token), ct: ct);
            plans.AddRange(batch.Select(b => b.Product).Where(p => p != null && p.ArchivedAt == null).Select(p => ToPlan(p!)));
            if (batch.Count < PageSize) { complete = true; break; }
        }
        return new PlanListDto(plans, complete);
    }

    private async Task<Product> ResolvePlanByHandle(string? handle, CancellationToken t, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        ProductResponse r;
        try
        {
            r = await Run(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle.Trim() }, cancellationToken: t), ct: ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, $"No plan with handle '{handle}'.");
        }
        if (r.Product.ArchivedAt != null) throw new BillingException(404, $"Plan '{handle}' is no longer available.");
        return r.Product;
    }

    private async Task<Product> ResolvePlanById(int planId, CancellationToken t, CancellationToken ct)
    {
        ProductResponse r;
        try
        {
            r = await Run(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t), ct: ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, $"No plan with id {planId}.");
        }
        if (r.Product.ArchivedAt != null) throw new BillingException(404, $"Plan {planId} is no longer available.");
        return r.Product;
    }

    // ------------------------------------------------------------------ identity & ownership

    private static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(401, "The token carries no user name.");

    private async Task<string> EmailOf(string username)
    {
        var u = await _users.FindByNameAsync(username);
        var email = u?.Email;
        if (string.IsNullOrWhiteSpace(email) && username.Contains('@')) email = username;
        if (string.IsNullOrWhiteSpace(email)) throw new BillingException(400, "Your account has no email address, which billing needs.");
        return email;
    }

    private async Task<HashSet<int>> ResolveCustomerIds(string username, string email, CancellationToken t, CancellationToken ct)
    {
        var ids = new HashSet<int>();
        try
        {
            var byRef = await Run(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: t), ct: ct);
            if (byRef.Customer.Id is int id) ids.Add(id);
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { /* no customer with that reference */ }

        // customers staff set up by hand carry the person's email and no reference
        var complete = false;
        for (var page = 1; page <= MaxCustomerPages; page++)
        {
            var batch = await Run(() => _client.Customers.ListCustomers(new ListCustomersRequest { Q = email, Page = page, PerPage = PageSize }, cancellationToken: t), ct: ct);
            foreach (var c in batch.Select(b => b.Customer))
            {
                if (c?.Id is int cid && string.IsNullOrEmpty(c.Reference)
                    && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase)) ids.Add(cid);
            }
            if (batch.Count < PageSize) { complete = true; break; }
        }
        if (!complete) throw new BillingException(503, "Could not resolve your customer record, try again later.");
        return ids;
    }

    private async Task<Subscription> LoadOwned(ClaimsPrincipal user, int subscriptionId, CancellationToken t, CancellationToken ct)
    {
        var username = UserName(user);
        var email = await EmailOf(username);
        var ids = await ResolveCustomerIds(username, email, t, ct);
        SubscriptionResponse r;
        try
        {
            r = await Run(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct: ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, $"No subscription {subscriptionId}.");
        }
        // someone else's subscription answers exactly like a missing one
        if (r.Subscription.Customer?.Id is not int cid || !ids.Contains(cid))
            throw new BillingException(404, $"No subscription {subscriptionId}.");
        return r.Subscription;
    }

    // ------------------------------------------------------------------ subscription page

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken t, CancellationToken ct)
    {
        var paid = (s.BalanceInCents ?? 0) <= 0;
        if (s.State == SubscriptionState.PastDue || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.SoftFailure) paid = false;
        if (paid && s.Id is int sid && s.State != SubscriptionState.Canceled)
        {
            var complete = false;
            for (var page = 1; page <= MaxInvoicePages && paid; page++)
            {
                var batch = await Run(() => _client.Invoices.ListInvoices(new ListInvoicesRequest { SubscriptionId = sid, Status = InvoiceStatus.Open, Page = page, PerPage = PageSize }, cancellationToken: t), ct: ct);
                foreach (var inv in batch.Invoices)
                {
                    if (inv.Status == InvoiceStatus.Open && decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0) { paid = false; break; }
                }
                if (batch.Invoices.Count < PageSize) { complete = true; break; }
            }
            if (paid && !complete) throw new BillingException(503, "Could not determine whether the subscription is paid, try again later.");
        }
        return new SubscriptionDto(s.Id, s.State?.Value, s.Product?.Id, s.Product?.Handle, s.Product?.Name,
            s.CurrentPeriodEndsAt, s.BalanceInCents ?? 0, paid, s.CanceledAt, s.Currency);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(ClaimsPrincipal user, int subscriptionId, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var s = await LoadOwned(user, subscriptionId, cts.Token, ct);
        return await ToDto(s, cts.Token, ct);
    }

    // ------------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var t = cts.Token;
        var plan = await ResolvePlanByHandle(planHandle, t, ct);
        var username = UserName(user);
        var email = await EmailOf(username);
        var ids = await ResolveCustomerIds(username, email, t, ct);
        var customerId = ids.Count > 0 ? ids.Min() : await CreateCustomer(username, email, t, ct);

        var site = await Run(() => _client.Sites.ReadSite(cancellationToken: t), ct: ct);
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var started = DateTimeOffset.UtcNow.AddSeconds(-5);
        var created = await Claimed($"subscribe:{customerId}:{plan.Handle}", "A subscription to this plan is already being created.", () =>
            Run(() => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription { ProductHandle = plan.Handle, CustomerId = customerId, PaymentCollectionMethod = method }
                }
            }, NoRetry, t), ListErrors, async st =>
            {
                var subs = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: st);
                return subs.FirstOrDefault(x => x.Subscription.Product?.Handle == plan.Handle && x.Subscription.CreatedAt >= started);
            }, ct));
        return await ToDto(created.Subscription, t, ct);
    }

    private async Task<int> CreateCustomer(string username, string email, CancellationToken t, CancellationToken ct)
    {
        var local = email.Split('@')[0];
        var key = $"customer:{username.ToLowerInvariant()}";
        if (!await TryClaim(key))
        {
            // another request is creating this shopper's customer: wait for it to appear
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(1000, t);
                var ids = await ResolveCustomerIds(username, email, t, ct);
                if (ids.Count > 0) return ids.Min();
            }
            throw new BillingException(409, "Your customer record is being created, try again.");
        }
        var keep = false;
        try
        {
            var r = await Run(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = local, Email = email, Reference = username }
                }
            }, NoRetry, t), ListErrors, async st =>
                await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: st), ct);
            return r.Customer.Id ?? throw new BillingException(502, "Maxio returned a customer without an id.");
        }
        catch (BillingException ex) when (ex.StatusCode is 502 or 504)
        {
            keep = true;
            throw;
        }
        finally
        {
            if (!keep) await Release(key);
        }
    }

    // ------------------------------------------------------------------ status changes

    private static bool Is(Subscription s, params SubscriptionState[] states) => s.State != null && states.Any(x => s.State == x);

    public async Task<SubscriptionDto> PauseAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var s = await LoadOwned(user, id, cts.Token, ct);
        if (!Is(s, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409, $"A subscription that is {s.State?.Value} cannot be paused; only active or trialing ones can.");
        var r = await Run(() => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, cts.Token),
            ListErrors, st => Reread(id, SubscriptionState.OnHold, st), ct);
        return await ToDto(r.Subscription, cts.Token, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var s = await LoadOwned(user, id, cts.Token, ct);
        if (!Is(s, SubscriptionState.OnHold))
            throw new BillingException(409, $"A subscription that is {s.State?.Value} cannot be resumed; only paused (on hold) ones can." +
                (Is(s, SubscriptionState.Canceled) ? " Use restart for a cancelled subscription." : ""));
        var r = await Run(() => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, cts.Token),
            ListErrors, st => Reread(id, null, st, SubscriptionState.OnHold), ct);
        return await ToDto(r.Subscription, cts.Token, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var s = await LoadOwned(user, id, cts.Token, ct);
        if (Is(s, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate))
            throw new BillingException(409, $"The subscription is already {s.State?.Value}.");
        var r = await Run(() => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: cts.Token),
            ListErrors, st => Reread(id, SubscriptionState.Canceled, st), ct);
        return await ToDto(r.Subscription, cts.Token, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var s = await LoadOwned(user, id, cts.Token, ct);
        if (!Is(s, SubscriptionState.Canceled))
            throw new BillingException(409, $"A subscription that is {s.State?.Value} cannot be restarted; only cancelled ones can.");
        var r = await Run(() => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, NoRetry, cts.Token),
            ListErrors, st => Reread(id, null, st, SubscriptionState.Canceled), ct);
        return await ToDto(r.Subscription, cts.Token, ct);
    }

    private async Task<SubscriptionResponse?> Reread(int id, SubscriptionState? expected, CancellationToken st, SubscriptionState? notState = null)
    {
        var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: st);
        var ok = expected != null ? r.Subscription.State == expected : r.Subscription.State != notState;
        return ok ? r : null;
    }

    public async Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int id, string? planHandle, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var t = cts.Token;
        var s = await LoadOwned(user, id, t, ct);
        var plan = await ResolvePlanByHandle(planHandle, t, ct);
        if (string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");
        var r = await Run(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
        }, cancellationToken: t), ListErrors, async st =>
        {
            var again = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: st);
            return again.Subscription.Product?.Handle == plan.Handle ? again : null;
        }, ct);
        if (r.Subscription.Product?.Handle != plan.Handle)
            throw new BillingException(409, "Maxio did not move the subscription to the new plan (the change was not applied).");
        return await ToDto(r.Subscription, t, ct);
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageDto> GetUsageAsync(ClaimsPrincipal user, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");
        using var cts = Budget(ct);
        var t = cts.Token;
        await LoadOwned(user, id, t, ct);
        var comps = await Run(() => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct: ct);
        var rows = new List<UsageComponentDto>();
        foreach (var c in comps.Select(x => x.Component).Where(c => c?.Kind == ComponentKind.MeteredComponent && c.ComponentId != null))
        {
            decimal qty = 0;
            var complete = false;
            for (var page = 1; page <= MaxUsagePages; page++)
            {
                var batch = await Run(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    SinceDate = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: t), ct: ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt is not DateTimeOffset at || DateOnly.FromDateTime(at.DateTime) != day) continue;
                    qty += QuantityOf(u.Quantity);
                }
                if (batch.Count < PageSize) { complete = true; break; }
            }
            rows.Add(new UsageComponentDto(c!.ComponentId, c.ComponentHandle, c.Name, c.UnitName, qty, complete));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), rows.Sum(r => r.Quantity), rows, rows.All(r => r.IsComplete));
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ staff: plans

    private static string Slug(string s) => Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.MonthlyPrice is not decimal price || price <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        var cents = price * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, "monthlyPrice can have at most two decimals.");

        var brand = await ResolveBrand(req);
        using var cts = Budget(ct);
        var t = cts.Token;
        var familyId = await FindOrCreateFamily(brand.Brand, t, ct);

        var name = req.Name.Trim();
        var r = await Claimed($"plan:{familyId}:{Slug(name)}", "A plan with that name is already being created.", () =>
            Run(() => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name,
                        Description = string.IsNullOrWhiteSpace(req.Description) ? name : req.Description!,
                        PriceInCents = (long)cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false
                    }
                }
            }, NoRetry, t), ListErrors, async st =>
            {
                var list = await _client.Products.ListProducts(new ListProductsRequest { PerPage = PageSize }, cancellationToken: st);
                return list.FirstOrDefault(p => p.Product.ProductFamily?.Id == familyId && p.Product.Name == name);
            }, ct));
        return ToPlan(r.Product);
    }

    private async Task<CatalogBrand> ResolveBrand(CreatePlanRequest req)
    {
        var all = await _brands.ListAsync();
        CatalogBrand? brand;
        if (req.BrandId is int bid) brand = all.FirstOrDefault(b => b.Id == bid);
        else if (!string.IsNullOrWhiteSpace(req.Brand)) brand = all.FirstOrDefault(b => string.Equals(b.Brand, req.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        else throw new BillingException(400, "brandId (or brand) is required.");
        return brand ?? throw new BillingException(400, "The brand is not one of the catalog's brands.");
    }

    /// <summary>The brand's Maxio product family: an existing one matched by name or derived handle, created only when none matches.</summary>
    private async Task<int> FindOrCreateFamily(string brandName, CancellationToken t, CancellationToken ct)
    {
        async Task<int?> Find(CancellationToken tok)
        {
            var fams = await Run(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: tok), ct: ct);
            var slug = Slug(brandName);
            return fams.Select(f => f.ProductFamily)
                .Where(f => f != null && f.ArchivedAt == null && f.Id != null &&
                    (string.Equals(f.Name?.Trim(), brandName.Trim(), StringComparison.OrdinalIgnoreCase) || f.Handle == slug))
                .OrderBy(f => f.Id).Select(f => f.Id).FirstOrDefault();
        }

        var found = await Find(t);
        if (found != null) return found.Value;

        var key = $"family:{Slug(brandName)}";
        if (!await TryClaim(key))
        {
            await Task.Delay(1500, t);
            return await Find(t) ?? throw new BillingException(409, "The brand's product family is being created, try again.");
        }
        var keep = false;
        try
        {
            var r = await Run(() => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName } }
            }, NoRetry, t), ListErrors, async st =>
            {
                var fams = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: st);
                return fams.FirstOrDefault(f => string.Equals(f.ProductFamily.Name, brandName, StringComparison.OrdinalIgnoreCase));
            }, ct);
            return r.ProductFamily.Id ?? throw new BillingException(502, "Maxio returned a product family without an id.");
        }
        catch (BillingException ex) when (ex.StatusCode == 422)
        {
            // the handle is taken: somebody made the family meanwhile
            var again = await Find(t);
            if (again != null) return again.Value;
            throw;
        }
        catch (BillingException ex) when (ex.StatusCode is 502 or 504)
        {
            keep = true;
            throw;
        }
        finally
        {
            if (!keep) await Release(key);
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Currency)) throw new BillingException(400, "currency is required.");
        if (req.Price is not decimal price || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        var currency = req.Currency.Trim().ToUpperInvariant();
        using var cts = Budget(ct);
        var t = cts.Token;
        var plan = await ResolvePlanById(planId, t, ct);
        var site = (await Run(() => _client.Sites.ReadSite(cancellationToken: t), ct: ct)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the site's own currency; the plan's price is already in it.");
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is not a currency enabled on the site.");
        if (plan.DefaultProductPricePointId is not int pricePointId)
            throw new BillingException(409, "The plan has no default price point to price.");

        async Task<ProductPricePoint> ReadPoint(CancellationToken tok) => (await Run(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId),
            PricePointId = PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true
        }, cancellationToken: tok), ct: ct)).PricePoint;

        var point = await ReadPoint(t);
        if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
            throw new BillingException(409, "The plan's price point has a trial or initial charge; Maxio needs a price for each, which this endpoint does not take.");

        var existing = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
        await Claimed($"currency:{pricePointId}:{currency}", "That currency price is already being set.", async () =>
        {
            if (existing?.Id is int existingId)
            {
                return await Run(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price }] }
                }, cancellationToken: t), ListErrors, async st => await ReadsAsPrice(pricePointId, planId, currency, price, st), ct);
            }
            return await Run(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Truncate(price), Role = CurrencyPriceRole.Baseline }]
                }
            }, NoRetry, t), ListErrors, async st => await ReadsAsPrice(pricePointId, planId, currency, price, st), ct);
        });

        // answer from what Maxio now holds, never from what we sent
        var after = (await ReadPoint(t)).CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
        if (after?.Price == null) throw new BillingException(409, "Maxio did not record the currency price.");
        if ((decimal)after.Price.Value != price)
            throw new BillingException(409, $"Maxio recorded {after.FormattedPrice ?? after.Price.Value.ToString(CultureInfo.InvariantCulture)} instead of the requested price.");
        return new CurrencyPriceDto(planId, currency, (decimal)after.Price.Value, after.FormattedPrice);
    }

    private async Task<CurrencyPricesResponse?> ReadsAsPrice(int pricePointId, int planId, string currency, decimal price, CancellationToken st)
    {
        var p = await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId), PricePointId = PricePointIdModel.Int(pricePointId), CurrencyPrices = true
        }, cancellationToken: st);
        var cp = p.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
        return cp?.Price != null && (decimal)cp.Price.Value == price ? new CurrencyPricesResponse { CurrencyPrices = [cp] } : null;
    }

    // ------------------------------------------------------------------ staff: next billing date

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, NextBillingDateRequest req, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(req.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");
        using var cts = Budget(ct);
        var t = cts.Token;
        SubscriptionResponse cur;
        try
        {
            cur = await Run(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct: ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, $"No subscription {id}.");
        }
        var s = cur.Subscription;
        if (!Is(s, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure))
            throw new BillingException(409, $"A subscription that is {s.State?.Value} is not billed, so it has no next billing date to set.");

        var offset = s.CurrentPeriodEndsAt?.Offset ?? s.CreatedAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new BillingException(400, "date must be after today.");

        // noon in the site's offset: a date can never slide to a neighbouring day
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        var r = await Run(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
        }, cancellationToken: t), ListErrors, async st =>
        {
            var again = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: st);
            return DateOnly.FromDateTime(again.Subscription.CurrentPeriodEndsAt?.DateTime ?? DateTime.MinValue) == day ? again : null;
        }, ct);
        var ends = r.Subscription.CurrentPeriodEndsAt;
        if (ends == null || DateOnly.FromDateTime(ends.Value.DateTime) != day)
            throw new BillingException(409, "Maxio did not apply the next billing date.");
        return new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ends);
    }
}
