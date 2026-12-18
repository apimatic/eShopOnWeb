using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int BrandId, string? Brand);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, int? PlanId,
    long? BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt, bool? Paid);
public record UsageRecordDto(long? Id, decimal Quantity, DateTimeOffset? CreatedAt, string? Memo);
public record UsageComponentDto(int ComponentId, string? Name, decimal TotalQuantity, IReadOnlyList<UsageRecordDto> Records, bool Truncated);
public record UsageDto(string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
public record NextBillingDateDto(int SubscriptionId, string NextBillingDate, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);

/// <summary>The one place that talks to Maxio (through the SDK) and turns its failures into BillingException.</summary>
public sealed partial class MaxioBillingService
{
    public const string BRAND_FAMILY_PREFIX = "eshop-brand-";
    private const int MaxPlanPages = 25;
    private const int MaxInvoicePages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _c;
    private readonly Converge _converge;
    private readonly ILogger<MaxioBillingService> _log;
    private bool? _relationshipInvoicing;

    public MaxioBillingService(MaxioAdvancedBillingClient client, Converge converge, ILogger<MaxioBillingService> log)
    {
        _c = client;
        _converge = converge;
        _log = log;
    }

    // ---------------------------------------------------------------- budget + error boundary

    /// <summary>Total budget for one request. Reads follow the caller's abort token, writes do not.</summary>
    public CancellationTokenSource Budgeted(CancellationToken requestAborted, bool write)
    {
        var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static string Reason(object? body, string fallback)
    {
        switch (body)
        {
            case null: return fallback;
            case ErrorListResponseModel l when l.Errors.Count > 0: return string.Join("; ", l.Errors);
            case ErrorArrayMapResponseModel am: return Flat(am);
            case RawError r:
                var s = r.ReadAsString();
                return string.IsNullOrWhiteSpace(s) || s.Length > 500 ? fallback : s;
            default:
                try { return JsonSerializer.Serialize(body, body.GetType()); } catch { return fallback; }
        }
    }

    private static string Flat(ErrorArrayMapResponseModel m)
    {
        if (m.Errors is null || m.Errors.Count == 0) return "The billing system refused the request.";
        var parts = m.Errors.Select(kv => kv.Value.ValueKind == JsonValueKind.Array
            ? $"{kv.Key}: {string.Join(" ", kv.Value.EnumerateArray().Select(x => x.ToString()).Distinct())}"
            : $"{kv.Key}: {kv.Value}");
        return string.Join("; ", parts);
    }

    private BillingException Refused(int status, object? body, string op)
    {
        if (status == 404) return new BillingException(404, Reason(body, "Not found in the billing system."));
        if (status is 401 or 403)
        {
            _log.LogError("Maxio credentials refused during {Op} ({Status})", op, status);
            return new BillingException(502, "The billing system is unavailable.");
        }
        if (status is 408 or 425 or 429 or 503) return new BillingException(503, "The billing system is temporarily unavailable.", true);
        if (status == 422) return new BillingException(422, Reason(body, "The billing system refused the request."));
        if (status >= 400 && status < 500) return new BillingException(409, Reason(body, "The billing system refused the request."));
        _log.LogError("Maxio {Op} answered {Status}", op, status);
        return new BillingException(502, "The billing system failed to process the request.", true);
    }

    private BillingException Transport(Exception ex, string op) => ex switch
    {
        SdkTimeoutException => new BillingException(503, "The billing system did not answer in time.", true, ex),
        SdkConnectionException => new BillingException(503, "The billing system is unreachable.", true, ex),
        ResponseDeserializationException rd => (int)rd.StatusCode is >= 200 and < 300
            ? Log502(ex, op, "The billing system returned a response that could not be processed.")
            : Refused((int)rd.StatusCode, null, op),
        _ => Log502(ex, op, "The billing system failed to process the request.")
    };

    private BillingException Log502(Exception ex, string op, string msg)
    {
        _log.LogError(ex, "Maxio call {Op} failed", op);
        return new BillingException(502, msg, true, ex);
    }

    /// <summary>Case B operation (RawError).</summary>
    private async Task<T> B<T>(string op, Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) { throw Refused((int)ex.StatusCode, ex.Error, op); }
        catch (SdkException ex) { throw Transport(ex, op); }
    }

    /// <summary>Case A operation: <paramref name="detail"/> reads the typed body behind the typed error.</summary>
    private async Task<T> A<T, TErr>(string op, Func<Task<T>> call, Func<TErr, object?> detail) where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex)
        {
            var body = detail(ex.Error);
            if (body is null && ex.Error.TryGetRawError(out var raw)) body = raw;
            throw Refused((int)ex.StatusCode, body, op);
        }
        catch (SdkException ex) { throw Transport(ex, op); }
    }

    private static object? L(bool ok, ErrorListResponseModel? m) => ok ? m : null;

    private static bool NotFound(BillingException e) => e.Status == 404 && !e.OutcomeUnknown;

    // ---------------------------------------------------------------- plan catalog

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) && ch < 128 ? ch : '-').ToArray();
        return string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private static int? BrandIdOf(Product p)
    {
        var h = p.ProductFamily?.Handle;
        if (h is null || !h.StartsWith(BRAND_FAMILY_PREFIX, StringComparison.Ordinal)) return null;
        return int.TryParse(h.AsSpan(BRAND_FAMILY_PREFIX.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    private static PlanDto ToPlan(Product p, int brandId, IReadOnlyList<CatalogBrand> brands) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m, brandId,
            brands.FirstOrDefault(b => b.Id == brandId)?.Brand);

    /// <summary>The plans a shopper can subscribe to: live products in a family of a current catalog brand.</summary>
    public async Task<PlanListDto> OfferedPlans(IReadOnlyList<CatalogBrand> brands, CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var ids = brands.Select(b => b.Id).ToHashSet();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var current = page;
            var batch = await B("ListProducts", async () => await _c.Products.ListProducts(
                new ListProductsRequest { Page = current, PerPage = 200 }, cancellationToken: ct));
            foreach (var pr in batch)
            {
                var p = pr.Product;
                if (p is null || p.ArchivedAt is not null || string.IsNullOrWhiteSpace(p.Handle)) continue;
                if (BrandIdOf(p) is { } bid && ids.Contains(bid)) plans.Add(ToPlan(p, bid, brands));
            }
            if (batch.Count < 200) return new PlanListDto(plans, false);
        }
        return new PlanListDto(plans, true);
    }

    /// <summary>Finds an offered plan by handle; cannot answer "not offered" when the list was cut short.</summary>
    private async Task<PlanDto> RequireOfferedPlan(string? handle, IReadOnlyList<CatalogBrand> brands, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(422, "A plan handle is required.");
        var offered = await OfferedPlans(brands, ct);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (offered.Truncated) throw new BillingException(503, "The plan catalog is too large to verify that plan.");
        throw new BillingException(422, $"'{handle}' is not a plan you can subscribe to.");
    }

    // ---------------------------------------------------------------- subscriptions

    private static SubscriptionDto ToDto(Subscription s, bool? paid = null) =>
        new(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.Product?.Id, s.BalanceInCents,
            s.CurrentPeriodEndsAt, s.CanceledAt, paid);

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await B("ReadSubscription", async () => await _c.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    /// <summary>A subscription the caller owns; anything else answers 404 so existence is not leaked.</summary>
    private async Task<Subscription> ReadOwned(int id, string user, CancellationToken ct)
    {
        Subscription s;
        try { s = await ReadSub(id, ct); }
        catch (BillingException e) when (NotFound(e)) { throw new BillingException(404, "Subscription not found."); }
        if (!string.Equals(s.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private async Task<bool> UsesRelationshipInvoicing(CancellationToken ct)
    {
        if (_relationshipInvoicing is { } known) return known;
        var site = await B("ReadSite", async () => await _c.Sites.ReadSite(cancellationToken: ct));
        _relationshipInvoicing = site.Site?.RelationshipInvoicingEnabled ?? false;
        return _relationshipInvoicing.Value;
    }

    private async Task<Customer> CustomerFor(string user, string email, CancellationToken ct)
    {
        return await _converge.Once("customer:" + user,
            async c =>
            {
                try
                {
                    var r = await B("ReadCustomerByReference", async () => await _c.Customers.ReadCustomerByReference(
                        new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: c));
                    return r.Customer is { } cu && string.Equals(cu.Reference, user, StringComparison.OrdinalIgnoreCase) ? cu : null;
                }
                catch (BillingException e) when (NotFound(e)) { return null; }
            },
            async c =>
            {
                var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
                var r = await A("CreateCustomer", async () => await _c.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                                LastName = "Shopper",
                                Email = email,
                                Reference = user
                            }
                        }
                    }, cancellationToken: c),
                    (CreateCustomerError e) => e.TryGetCustomerErrorResponseModel(out var m) ? m : null);
                return r.Customer ?? throw new BillingException(502, "The billing system returned no customer.");
            }, ct);
    }

    public async Task<SubscriptionDto> Subscribe(string user, string email, string? planHandle,
        IReadOnlyList<CatalogBrand> brands, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, brands, ct);
        var customer = await CustomerFor(user, email, ct);
        var customerId = customer.Id ?? throw new BillingException(502, "The billing system returned a customer without an id.");
        var method = await UsesRelationshipInvoicing(ct) ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        static bool Live(Subscription s) => s.State is { } st && st != SubscriptionState.Canceled
            && st != SubscriptionState.Expired && st != SubscriptionState.FailedToCreate;

        var sub = await _converge.Once($"sub:{user}:{plan.Handle}",
            async c =>
            {
                var list = await B("ListCustomerSubscriptions", async () => await _c.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: c));
                return list.Select(x => x.Subscription)
                    .FirstOrDefault(s => s is not null && Live(s) && s.Product?.Handle == plan.Handle);
            },
            async c =>
            {
                var r = await A("CreateSubscription", async () => await _c.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method
                            }
                        }
                    }, new RequestOptions { MaxRetries = 0 }, c),
                    (CreateSubscriptionError e) => L(e.TryGetErrorListResponseModel(out var m), m));
                return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            }, ct);
        return ToDto(sub);
    }

    public async Task<SubscriptionDto> GetSubscription(string user, int id, CancellationToken ct)
    {
        var s = await ReadOwned(id, user, ct);
        return ToDto(s, await IsPaid(s, ct));
    }

    /// <summary>paid = owes nothing: no balance on the subscription and nothing due on its live invoices.</summary>
    private async Task<bool> IsPaid(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is > 0) return false;
        for (var page = 1; page <= MaxInvoicePages; page++)
        {
            var current = page;
            var r = await B("ListInvoices", async () => await _c.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = s.Id, Page = current, PerPage = 200 }, cancellationToken: ct));
            foreach (var inv in r.Invoices)
            {
                if (inv.SubscriptionId is { } sid && sid != s.Id) continue;
                if (inv.Status == InvoiceStatus.Draft || inv.Status == InvoiceStatus.Voided || inv.Status == InvoiceStatus.Canceled) continue;
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            }
            if (r.Invoices.Count < 200) return true;
        }
        throw new BillingException(502, "Cannot determine the payment status of this subscription.");
    }

    // ---------------------------------------------------------------- state changes

    private static BillingException NoSub() => new(502, "The billing system returned no subscription.");

    public async Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct)
    {
        var s = await ReadOwned(id, user, ct);
        if (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired)
            throw new BillingException(409, "A cancelled subscription cannot be paused.");
        var done = await _converge.Once($"pause:{id}",
            async c => (await ReadSub(id, c)) is { State: { } st } r && st == SubscriptionState.OnHold ? r : null,
            async c => (await A("PauseSubscription", async () => await _c.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                (PauseSubscriptionError e) => L(e.TryGetErrorListResponseModel(out var m), m))).Subscription ?? throw NoSub(), ct);
        return ToDto(done);
    }

    public async Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct)
    {
        var s = await ReadOwned(id, user, ct);
        if (s.State != SubscriptionState.OnHold)
        {
            if (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired)
                throw new BillingException(409, "A cancelled subscription cannot be resumed; restart it instead.");
            return ToDto(s); // already running
        }
        var done = await _converge.Once($"resume:{id}",
            async c => (await ReadSub(id, c)) is { } r && r.State != SubscriptionState.OnHold ? r : null,
            async c => (await A("ResumeSubscription", async () => await _c.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                (ResumeSubscriptionError e) => L(e.TryGetErrorListResponseModel(out var m), m))).Subscription ?? throw NoSub(), ct);
        return ToDto(done);
    }

    public async Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct)
    {
        await ReadOwned(id, user, ct);
        var done = await _converge.Once($"cancel:{id}",
            async c => (await ReadSub(id, c)) is { } r && r.State == SubscriptionState.Canceled ? r : null,
            async c => (await A("CancelSubscription", async () => await _c.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                (CancelSubscriptionError e) => e.TryGetCancelSubscriptionErrorResponse(out var m) ? m : null)).Subscription ?? throw NoSub(), ct);
        return ToDto(done);
    }

    public async Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct)
    {
        var s = await ReadOwned(id, user, ct);
        if (s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired
            && s.State != SubscriptionState.Unpaid && s.State != SubscriptionState.TrialEnded)
        {
            if (s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing) return ToDto(s); // already running
            throw new BillingException(409, $"A subscription in state '{s.State?.Value}' cannot be restarted.");
        }
        var done = await _converge.Once($"restart:{id}",
            async c => (await ReadSub(id, c)) is { State: { } st } r && (st == SubscriptionState.Active || st == SubscriptionState.Trialing) ? r : null,
            async c => (await A("ReactivateSubscription", async () => await _c.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: c),
                (ReactivateSubscriptionError e) => L(e.TryGetErrorListResponseModel(out var m), m))).Subscription ?? throw NoSub(), ct);
        return ToDto(done);
    }

    public async Task<SubscriptionDto> Switch(string user, int id, string? planHandle,
        IReadOnlyList<CatalogBrand> brands, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, brands, ct);
        var s = await ReadOwned(id, user, ct);
        var done = await _converge.Once($"switch:{id}:{plan.Handle}",
            async c => (await ReadSub(id, c)) is { } r && r.Product?.Handle == plan.Handle ? r : null,
            async c =>
            {
                if (s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing)
                {
                    var m = await A("MigrateSubscriptionProduct", async () => await _c.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                            }
                        }, cancellationToken: c),
                        (MigrateSubscriptionProductError e) => L(e.TryGetErrorListResponseModel(out var x), x));
                    return m.Subscription ?? throw NoSub();
                }
                var u = await A("UpdateSubscription", async () => await _c.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                    }, cancellationToken: c),
                    (UpdateSubscriptionError e) => L(e.TryGetErrorListResponseModel(out var x), x));
                return u.Subscription ?? throw NoSub();
            }, ct);
        if (done.Product?.Handle != plan.Handle)
            throw new BillingException(409, "The billing system did not move the subscription to the requested plan.");
        return ToDto(done);
    }
}
