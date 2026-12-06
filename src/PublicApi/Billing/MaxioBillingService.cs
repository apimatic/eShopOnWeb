using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int Interval, string IntervalUnit, int BrandId, string Brand);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Partial);
public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string? State, bool Paid, bool Partial, long? BalanceInCents, DateTimeOffset? NextBillingAt, string? Currency);
public record UsageEntryDto(long? Id, DateTimeOffset? RecordedAt, decimal Quantity, string? Memo);
public record ComponentUsageDto(int ComponentId, string? Name, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Usages);
public record UsageDayDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Partial);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
public record NextBillingDto(int SubscriptionId, DateTimeOffset? NextBillingAt);

/// <summary>Billing logic over the Maxio SDK. Maxio is the system of record; nothing is stubbed.</summary>
public partial class MaxioBillingService
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 20;
    private const int MaxInvoicePages = 10;
    private const int MaxUsagePages = 10;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly CatalogContext _db;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient maxio, CatalogContext db, IRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> log)
    {
        _maxio = maxio;
        _db = db;
        _brands = brands;
        _users = users;
        _log = log;
    }

    // ---------------------------------------------------------------- helpers

    public static string BuyerOf(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no user identity.");
        return name.Trim().ToLowerInvariant();
    }

    /// <summary>One total bound for a request: the caller's own cancellation plus a 45 s budget.</summary>
    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private static string DescribeAny(object? body)
    {
        try { return JsonSerializer.Serialize(body, body?.GetType() ?? typeof(object)); } catch { return "no detail"; }
    }

    private static string SafeRaw(RawError raw)
    {
        try { return raw.ReadAsString(); } catch { return "no detail"; }
    }

    private static string RawReason(RawError e) => SafeRaw(e);

    // Typed errors: the reason is the typed body, else the raw body.
    private static string TypedReason(ApiError e)
    {
        if (e.TryGetRawError(out var raw)) return SafeRaw(raw);
        return DescribeAny(e);
    }

    private static string ErrList(bool ok, MaxioAdvancedBilling.Models.ErrorListResponse1? v, ApiError e) =>
        ok && v is not null ? string.Join("; ", v.Errors) : TypedReason(e);

    /// <summary>
    /// Runs one SDK call and translates every SDK failure: a Maxio refusal becomes <see cref="MaxioRefusal"/>,
    /// no usable answer becomes <see cref="MaxioUnknownOutcome"/> (a write may have landed).
    /// </summary>
    private async Task<T> Call<T, TErr>(Func<Task<T>> call, Func<TErr, string> describe) where TErr : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            var reason = describe(ex.Error);
            _log.LogWarning("Maxio refused {Method} {Uri}: HTTP {Status} {Reason}", ex.Method, ex.RequestUri, (int)ex.StatusCode, reason);
            throw new MaxioRefusal(ex.StatusCode, reason, ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode >= 400)
        {
            throw new MaxioRefusal(ex.StatusCode, "Maxio answered with a body the app could not read.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new MaxioUnknownOutcome("Maxio answered but the answer could not be read.", ex);
        }
        catch (ApiException ex)
        {
            throw new MaxioRefusal(ex.StatusCode, "Maxio refused the request.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio connection failure");
            throw new MaxioUnknownOutcome("Maxio did not answer.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing provider unavailable.", ex);
        }
    }

    private Task<T> CallRaw<T>(Func<Task<T>> f) => Call<T, RawError>(f, RawReason);

    private static BillingException ToBilling(MaxioRefusal r)
    {
        var code = (int)r.Status;
        if (code is 401 or 403) return new BillingException(502, "Billing provider unavailable.", r);
        if (code == 429) return new BillingException(503, "Billing provider is busy, try again later.", r);
        if (code == 404) return new BillingException(404, r.Reasons.Length > 0 ? $"Not found: {r.Reasons}" : "Not found.", r);
        if (code is >= 400 and < 500) return new BillingException(422, r.Reasons, r);
        return new BillingException(502, "Billing provider failed.", r);
    }

    private static BillingException Unknown(string what, MaxioUnknownOutcome u) =>
        new(502, $"{what}: the outcome is unknown because Maxio did not answer; check the resource before retrying.", u);

    // ---------------------------------------------------------------- plans

    private static string FamilyHandle(int brandId) => $"eshop-brand-{brandId}";

    private async Task<(IReadOnlyList<PlanDto> Plans, bool Partial)> ListPlansCore(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var byFamily = brands.ToDictionary(b => FamilyHandle(b.Id), b => b);
        var plans = new List<PlanDto>();
        var partial = false;
        try
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxPlanPages) { partial = true; break; }
                var products = await CallRaw(() => _maxio.Products.ListProducts(
                    new ListProductsRequest { Page = page, PerPage = PlansPerPage }, cancellationToken: ct));
                foreach (var pr in products)
                {
                    var p = pr.Product;
                    var fh = p.ProductFamily?.Handle;
                    if (fh is null || !byFamily.TryGetValue(fh, out var brand) || p.Id is null || p.Handle is null || p.ArchivedAt is not null)
                        continue;
                    plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, (p.PriceInCents ?? 0) / 100m,
                        p.Interval ?? 1, p.IntervalUnit?.Value ?? "month", brand.Id, brand.Brand));
                }
                if (products.Count < PlansPerPage) break;
            }
        }
        catch (MaxioRefusal r) { throw ToBilling(r); }
        catch (MaxioUnknownOutcome u) { throw Unknown("Listing plans", u); }
        return (plans, partial);
    }

    public async Task<PlanListDto> ListPlans(CancellationToken ct)
    {
        using var cts = Budget(ct);
        var (plans, partial) = await ListPlansCore(cts.Token);
        return new PlanListDto(plans, partial);
    }

    /// <summary>The plan handle must be one the plans list offers.</summary>
    private async Task<PlanDto> RequirePlanByHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var (plans, partial) = await ListPlansCore(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (partial) throw new BillingException(422, "The plan catalog is too large to verify this plan; try again later.");
        throw new BillingException(404, $"There is no plan with handle '{handle}'.");
    }

    // ---------------------------------------------------------------- customers

    private async Task<int> ReadCustomerId(string buyer, CancellationToken ct)
    {
        var c = await CallRaw(() => _maxio.Customers.ReadCustomerByReference(
            new ReadCustomerByReferenceRequest { Reference = buyer }, cancellationToken: ct));
        return c.Customer.Id ?? throw new BillingException(502, "Billing provider returned a customer without an id.");
    }

    /// <summary>Re-read, or create, the customer the caller's request implies.</summary>
    private async Task<int> EnsureCustomer(string buyer, CancellationToken ct)
    {
        try { return await ReadCustomerId(buyer, ct); }
        catch (MaxioRefusal r) when (r.Status == HttpStatusCode.NotFound) { }
        catch (MaxioUnknownOutcome u) { throw Unknown("Reading the customer", u); }

        var user = await _users.FindByNameAsync(buyer) ?? throw new BillingException(404, "The signed-in user does not exist.");
        var email = user.Email ?? user.UserName ?? buyer;
        var first = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        try
        {
            var created = await Call<CustomerResponse, CreateCustomerError>(() => _maxio.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first, LastName = user.UserName ?? buyer, Email = email, Reference = buyer
                        }
                    }
                }, NoRetry, ct), TypedReason);
            return created.Customer.Id ?? throw new BillingException(502, "Billing provider returned a customer without an id.");
        }
        catch (MaxioRefusal r) when ((int)r.Status == 422)
        {
            // another request just made the customer: answer with what the re-read finds
            try { return await ReadCustomerId(buyer, ct); }
            catch (MaxioRefusal) { throw ToBilling(r); }
        }
        catch (MaxioUnknownOutcome u)
        {
            try { return await ReadCustomerId(buyer, ct); }
            catch (MaxioRefusal) { throw Unknown("Creating the customer", u); }
            catch (MaxioUnknownOutcome) { throw Unknown("Creating the customer", u); }
        }
    }

    // ---------------------------------------------------------------- claims

    /// <summary>The claim is a write of its own, made before the SDK call; the store refuses a second claim.</summary>
    private async Task TakeClaim(string key, string? externalRef, string conflictMessage, CancellationToken ct)
    {
        try
        {
            _db.BillingClaims.Add(new BillingClaim(key, externalRef));
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, conflictMessage, ex);
        }
    }

    private async Task ReleaseClaim(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.BillingClaims.FindAsync(key);
            if (row is not null) { _db.BillingClaims.Remove(row); await _db.SaveChangesAsync(CancellationToken.None); }
        }
        catch (Exception ex) { _log.LogError(ex, "Could not release billing claim {Key}", key); }
    }

    private async Task SetClaimRef(string key, string value)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.BillingClaims.FindAsync(key);
            if (row is not null) { row.ExternalRef = value; await _db.SaveChangesAsync(CancellationToken.None); }
        }
        catch (Exception ex) { _log.LogError(ex, "Could not record billing claim {Key}", key); }
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> Subscribe(string buyer, string? planHandle, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var token = cts.Token;
        var plan = await RequirePlanByHandle(planHandle, token);

        var claimId = Guid.NewGuid().ToString("N");
        var key = $"sub:{buyer}:{plan.Handle}";
        await TakeClaim(key, claimId, $"You already hold a subscription to '{plan.Handle}'; restart it instead.", token);

        try
        {
            var method = await CollectionMethodForSite(token);
            Subscription sub;
            try
            {
                sub = await CreateSubscriptionCall(buyer, plan.Handle, method, claimId, token);
            }
            catch (MaxioRefusal r) when ((int)r.Status == 422 && r.Reasons.Contains("customer", StringComparison.OrdinalIgnoreCase))
            {
                // the customer the request implies is missing: create (or re-read) it, then send the write once more
                await EnsureCustomer(buyer, token);
                sub = await CreateSubscriptionCall(buyer, plan.Handle, method, claimId, token);
            }
            await SetClaimRef(key, sub.Id?.ToString(CultureInfo.InvariantCulture) ?? claimId);
            return await ToDto(sub, token);
        }
        catch (MaxioRefusal r)
        {
            await ReleaseClaim(key);
            throw ToBilling(r);
        }
        catch (BillingException)
        {
            // an unknown outcome keeps the claim (it is settled by the reference); other refusals release it
            if (!_keepClaim) await ReleaseClaim(key);
            throw;
        }
    }

    // set while an unknown outcome is being reported so the claim is kept
    private bool _keepClaim;

    private async Task<MaxioAdvancedBilling.Models.Enums.CollectionMethod> CollectionMethodForSite(CancellationToken ct)
    {
        try
        {
            var site = await CallRaw(() => _maxio.Sites.ReadSite(cancellationToken: ct));
            return site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        }
        catch (MaxioRefusal r) { throw ToBilling(r); }
        catch (MaxioUnknownOutcome u) { throw Unknown("Reading the billing site", u); }
    }

    private async Task<Subscription> CreateSubscriptionCall(string buyer, string planHandle, CollectionMethod method, string claimId, CancellationToken ct)
    {
        try
        {
            var created = await Call<SubscriptionResponse, CreateSubscriptionError>(() => _maxio.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerReference = buyer,
                            PaymentCollectionMethod = method,
                            Reference = claimId
                        }
                    }
                }, NoRetry, ct), e => ErrList(e.TryGetErrorListResponse1(out var v), v, e));
            return created.Subscription;
        }
        catch (MaxioUnknownOutcome u)
        {
            // settle: the write may have landed. Re-read by the reference we sent.
            try
            {
                var found = await Call<SubscriptionResponse, FindSubscriptionError>(() => _maxio.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = claimId }, cancellationToken: ct), TypedReason);
                return found.Subscription;
            }
            catch (MaxioRefusal) { _keepClaim = true; throw Unknown("Subscribing", u); }
            catch (MaxioUnknownOutcome) { _keepClaim = true; throw Unknown("Subscribing", u); }
        }
    }

    // ---------------------------------------------------------------- read subscription

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        try
        {
            return (await CallRaw(() => _maxio.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
        }
        catch (MaxioRefusal r) when (r.Status == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.", r);
        }
        catch (MaxioRefusal r) { throw ToBilling(r); }
        catch (MaxioUnknownOutcome u) { throw Unknown("Reading the subscription", u); }
    }

    /// <summary>The subscription must be the signed-in user's; anything else answers 404.</summary>
    private async Task<Subscription> LoadOwned(int id, string buyer, CancellationToken ct)
    {
        var sub = await ReadSub(id, ct);
        if (!string.Equals(sub.Customer?.Reference, buyer, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<SubscriptionDto> ToDto(Subscription sub, CancellationToken ct)
    {
        var (paid, partial) = await IsPaid(sub, ct);
        return new SubscriptionDto(sub.Id ?? 0, sub.Product?.Handle, sub.Product?.Name, sub.State?.Value, paid, partial,
            sub.BalanceInCents, sub.CurrentPeriodEndsAt, sub.Currency);
    }

    /// <summary>paid = no balance and no open invoice with an amount due.</summary>
    private async Task<(bool Paid, bool Partial)> IsPaid(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is null || sub.BalanceInCents != 0) return (false, false);
        try
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxInvoicePages) return (false, true);
                var resp = await CallRaw(() => _maxio.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = sub.Id, Status = InvoiceStatus.Open, Page = page, PerPage = 200
                }, cancellationToken: ct));
                foreach (var inv in resp.Invoices)
                {
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0m)
                        return (false, false);
                }
                if (resp.Invoices.Count < 200) return (true, false);
            }
        }
        catch (MaxioRefusal r) { throw ToBilling(r); }
        catch (MaxioUnknownOutcome u) { throw Unknown("Reading invoices", u); }
    }

    public async Task<SubscriptionDto> GetSubscription(string buyer, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var sub = await LoadOwned(id, buyer, cts.Token);
        return await ToDto(sub, cts.Token);
    }
}
