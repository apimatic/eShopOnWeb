using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A failure the app reports to the caller as a 4xx (or 5xx for provider trouble) with a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) { Status = status; }
}

public record PlanDto(int PlanId, string Handle, string Name, decimal MonthlyPrice, string? Brand, string? Interval);
public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int SubscriptionId, string State, string? PlanHandle, string? PlanName, bool Paid, long BalanceInCents, DateTimeOffset? NextBillingAt);
public record UsageEntryDto(long? Id, decimal Quantity, DateTimeOffset? CreatedAt, string? Memo);
public record ComponentUsageDto(int? ComponentId, string? Name, string? UnitName, decimal Total, bool Truncated, IReadOnlyList<UsageEntryDto> Usages);
public record DayUsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components);
public record AdminPlanDto(int PlanId, string Handle, string Name, decimal MonthlyPrice, string Brand);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? Formatted);

public class MaxioBillingService
{
    private const int PAGE = 200;
    private const int MAX_PAGES = 50;
    private const string BRAND_FAMILY_PREFIX = "eshop-brand-";

    // In-flight claims: a second caller with the same key is refused before it reaches Maxio.
    private static readonly ConcurrentDictionary<string, byte> Claims = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IRepository<CatalogBrand> brands, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _brands = brands;
        _log = log;
    }

    // ---------------------------------------------------------------- error boundary

    private static BillingException Refused(HttpStatusCode status, string? detail, Exception inner)
    {
        var s = (int)status;
        var text = string.IsNullOrWhiteSpace(detail) ? $"Maxio refused the request (HTTP {s})." : detail!;
        return s switch
        {
            404 => new BillingException(404, text, inner),
            401 or 403 => new BillingException(502, "Billing provider unavailable.", inner),
            429 => new BillingException(503, "Billing provider is busy, try again later.", inner),
            >= 400 and < 500 => new BillingException(422, text, inner),
            _ => new BillingException(502, "Billing provider failed.", inner)
        };
    }

    private async Task<T> CallRaw<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex)
        {
            string? body = null;
            try { body = ex.Error.ReadAsString(); } catch { /* ignore */ }
            _log.LogWarning("Maxio call failed with HTTP {Status}", (int)ex.StatusCode);
            throw Refused(ex.StatusCode, ex.StatusCode == HttpStatusCode.NotFound ? "Not found." : Trim(body), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Maxio returned an unreadable body (HTTP {Status})", (int)ex.StatusCode);
            throw new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing provider credentials are not usable.", ex);
        }
    }

    private async Task<T> Call<T, TErr>(Func<Task<T>> call, Func<TErr, string?> detail) where TErr : ApiError
    {
        try { return await CallRaw(call); }
        catch (ApiException<TErr> ex)
        {
            _log.LogWarning("Maxio call failed with HTTP {Status}", (int)ex.StatusCode);
            string? d = null;
            try { d = detail(ex.Error); } catch { /* ignore */ }
            if (d is null && ex.Error.TryGetRawError(out var raw)) d = Trim(raw.ReadAsString());
            throw Refused(ex.StatusCode, d, ex);
        }
    }

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : (s.Length > 300 ? s[..300] : s);

    private static string? Errs(ErrorListResponse1? e) => e is null ? null : string.Join("; ", e.Errors);

    private static string? Json(object? o) => o is null ? null : Trim(JsonSerializer.Serialize(o));

    private IDisposable Claim(string key, string conflictMessage)
    {
        if (!Claims.TryAdd(key, 0)) throw new BillingException(409, conflictMessage);
        return new Release(key);
    }

    private sealed class Release : IDisposable
    {
        private readonly string _key;
        public Release(string key) { _key = key; }
        public void Dispose() => Claims.TryRemove(_key, out _);
    }

    // ---------------------------------------------------------------- plans

    /// <summary>The single definition of "plans a shopper can subscribe to".</summary>
    public async Task<(List<ProductResponse> Plans, bool Truncated)> LoadPlans(CancellationToken ct)
    {
        var all = new List<ProductResponse>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) { truncated = true; break; }
            var batch = await CallRaw(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PAGE }, cancellationToken: ct));
            all.AddRange(batch);
            if (batch.Count < PAGE) break;
        }
        var offered = all.Where(p => p.Product.ArchivedAt is null && p.Product.RequireCreditCard != true
                                     && !string.IsNullOrEmpty(p.Product.Handle)).ToList();
        return (offered, truncated);
    }

    public async Task<PlansResponse> ListPlans(CancellationToken ct)
    {
        var (plans, truncated) = await LoadPlans(ct);
        var brandNames = await BrandNamesByFamilyHandle();
        var dtos = plans.Select(p => ToPlanDto(p.Product, brandNames)).ToList();
        return new PlansResponse(dtos, truncated);
    }

    private async Task<Dictionary<string, string>> BrandNamesByFamilyHandle()
    {
        var brands = await _brands.ListAsync();
        return brands.ToDictionary(b => BRAND_FAMILY_PREFIX + b.Id, b => b.Brand);
    }

    private static PlanDto ToPlanDto(Product p, Dictionary<string, string> brandNames)
    {
        string? brand = null;
        var fh = p.ProductFamily?.Handle;
        if (fh is not null) brandNames.TryGetValue(fh, out brand);
        return new PlanDto(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m, brand,
            p.Interval is null ? null : $"{p.Interval} {p.IntervalUnit}");
    }

    private async Task<Product> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, _) = await LoadPlans(ct);
        var match = plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle, StringComparison.Ordinal));
        if (match is null) throw new BillingException(400, $"'{handle}' is not a plan that can be subscribed to.");
        return match.Product;
    }

    // ---------------------------------------------------------------- customers & ownership

    public static string ReferenceFor(string username) => "eshop:" + username.Trim().ToLowerInvariant();

    private async Task<int> EnsureCustomer(string username, CancellationToken ct)
    {
        var reference = ReferenceFor(username);
        var found = await TryReadCustomer(reference, ct);
        if (found is not null) return found.Value;

        using var claim = Claim("customer:" + reference, "Your billing profile is being created, retry shortly.");
        found = await TryReadCustomer(reference, ct);
        if (found is not null) return found.Value;

        var at = username.IndexOf('@');
        var local = at > 0 ? username[..at] : username;
        var email = at > 0 ? username : $"{local}@example.invalid";
        var created = await Call<CustomerResponse, CreateCustomerError>(
            () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = reference }
                }
            }, cancellationToken: ct),
            e => e.TryGetCustomerErrorResponse1(out var b) ? Json(b.Errors) : null);
        return created.Customer.Id ?? throw new BillingException(502, "Billing provider returned no customer id.");
    }

    private async Task<int?> TryReadCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw Refused(ex.StatusCode, null, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new BillingException(502, "Billing provider credentials are not usable.", ex);
        }
    }

    private async Task<Subscription> ReadSubscriptionRaw(int id, CancellationToken ct)
    {
        var r = await CallRaw(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
    }

    private async Task<Subscription> LoadOwned(string username, int id, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSubscriptionRaw(id, ct); }
        catch (BillingException ex) when (ex.Status == 404) { throw NotFound(); }
        if (!string.Equals(sub.Customer?.Reference, ReferenceFor(username), StringComparison.Ordinal)) throw NotFound();
        return sub;
    }

    private static BillingException NotFound() => new(404, "Subscription not found.");

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> Subscribe(string username, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, ct);
        var customerId = await EnsureCustomer(username, ct);
        using var claim = Claim($"subscribe:{customerId}:{plan.Handle}", "A subscription request for this plan is already in progress.");

        var site = await CallRaw(() => _client.Sites.ReadSite(cancellationToken: ct));
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var created = await Call<SubscriptionResponse, CreateSubscriptionError>(
            () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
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
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null);
        var sub = created.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
        return await ToDto(sub, ct);
    }

    // ---------------------------------------------------------------- page

    public async Task<SubscriptionDto> GetSubscription(string username, int id, CancellationToken ct)
        => await ToDto(await LoadOwned(username, id, ct), ct);

    private async Task<SubscriptionDto> ToDto(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is null) throw new BillingException(502, "Balance is unavailable for this subscription.");
        var paid = sub.BalanceInCents <= 0 && !await HasOpenDue(sub.Id ?? 0, ct);
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.Value ?? "unknown", sub.Product?.Handle, sub.Product?.Name,
            paid, sub.BalanceInCents.Value, sub.CurrentPeriodEndsAt);
    }

    private async Task<bool> HasOpenDue(int subscriptionId, CancellationToken ct)
    {
        foreach (var status in new[] { InvoiceStatus.Open, InvoiceStatus.Pending, InvoiceStatus.Processing })
        {
            for (var page = 1; ; page++)
            {
                if (page > 20) throw new BillingException(502, "Invoice history too long to verify payment.");
                var batch = await CallRaw(() => _client.Invoices.ListInvoices(
                    new ListInvoicesRequest { SubscriptionId = subscriptionId, Status = status, Page = page, PerPage = PAGE }, cancellationToken: ct));
                foreach (var inv in batch.Invoices)
                {
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) ? due > 0 : true)
                        return true;
                }
                if (batch.Invoices.Count < PAGE) break;
            }
        }
        return false;
    }

    // ---------------------------------------------------------------- state changes

    private static BillingException Conflict(string m) => new(409, m);

    public async Task<SubscriptionDto> Pause(string username, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(username, id, ct);
        if (sub.State == SubscriptionState.OnHold) throw Conflict("Subscription is already paused.");
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw Conflict($"A subscription in state '{sub.State?.Value}' cannot be paused.");
        var r = await Call<SubscriptionResponse, PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null);
        return await ToDto(r.Subscription ?? sub, ct);
    }

    public async Task<SubscriptionDto> Resume(string username, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(username, id, ct);
        if (sub.State != SubscriptionState.OnHold)
            throw Conflict("Only a paused subscription can be resumed.");
        var r = await Call<SubscriptionResponse, ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null);
        return await ToDto(r.Subscription ?? sub, ct);
    }

    public async Task<SubscriptionDto> Cancel(string username, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(username, id, ct);
        if (sub.State == SubscriptionState.Canceled) throw Conflict("Subscription is already canceled.");
        var r = await Call<SubscriptionResponse, CancelSubscriptionError>(
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? Json(b) : null);
        return await ToDto(r.Subscription ?? sub, ct);
    }

    public async Task<SubscriptionDto> Restart(string username, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(username, id, ct);
        if (sub.State != SubscriptionState.Canceled) throw Conflict("Only a canceled subscription can be restarted.");
        var r = await Call<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null);
        return await ToDto(r.Subscription ?? sub, ct);
    }

    public async Task<SubscriptionDto> Switch(string username, int id, string? planHandle, CancellationToken ct)
    {
        var sub = await LoadOwned(username, id, ct);
        var plan = await RequireOfferedPlan(planHandle, ct);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw Conflict("The subscription is already on this plan.");
        await Call<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null);
        var after = await ReadSubscriptionRaw(id, ct);
        if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(502, $"Plan switch was not applied (subscription is on '{after.Product?.Handle}').");
        return await ToDto(after, ct);
    }

    // ---------------------------------------------------------------- usage

    public async Task<DayUsageResponse> UsageForDay(string username, int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a valid calendar date in the form YYYY-MM-DD.");
        await LoadOwned(username, id, ct);

        var comps = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component).Where(c => c.Kind == ComponentKind.MeteredComponent
                                                                || c.Kind == ComponentKind.PrepaidUsageComponent).ToList();
        var result = new List<ComponentUsageDto>();
        foreach (var c in metered)
        {
            if (c.ComponentId is null) continue;
            var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);
            var entries = new List<UsageEntryDto>();
            var truncated = false;
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) { truncated = true; break; }
                var batch = await CallRaw(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c.ComponentId.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PAGE
                }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is null || u.CreatedAt.Value.Date != day.Date) continue;
                    entries.Add(new UsageEntryDto(u.Id, QuantityOf(u.Quantity), u.CreatedAt, u.Memo));
                }
                if (batch.Count < PAGE) break;
            }
            result.Add(new ComponentUsageDto(c.ComponentId, c.Name, c.UnitName, entries.Sum(e => e.Quantity), truncated, entries));
        }
        return new DayUsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "Usage quantity could not be read.");
    }

    // ---------------------------------------------------------------- admin: plans

    public async Task<AdminPlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brandName, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice must be a non-negative amount with at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(brandName) && brandId is null) throw new BillingException(400, "brand is required.");

        var brands = await _brands.ListAsync();
        var brand = brandId is not null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brandName!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null) throw new BillingException(400, "brand is not one of the catalog brands.");

        var familyHandle = BRAND_FAMILY_PREFIX + brand.Id;
        var handle = Slug(name!) + "-b" + brand.Id;
        using var claim = Claim("plan:" + handle, "A plan with this name for the brand is being created.");

        await EnsureFamily(familyHandle, brand.Brand, ct);
        var cents = (long)decimal.Round(monthlyPrice.Value * 100m);
        var created = await Call<ProductResponse, CreateProductError>(
            () => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = "handle:" + familyHandle,
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name!.Trim(),
                        Description = name.Trim(),
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle,
                        RequireCreditCard = false
                    }
                }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null);
        var p = created.Product;
        return new AdminPlanDto(p.Id ?? 0, p.Handle ?? handle, p.Name ?? name!, (p.PriceInCents ?? cents) / 100m, brand.Brand);
    }

    private async Task EnsureFamily(string handle, string brandName, CancellationToken ct)
    {
        var families = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        if (families.Any(f => f.ProductFamily.Handle == handle)) return;
        using var claim = Claim("family:" + handle, "The brand's plan family is being created, retry shortly.");
        families = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        if (families.Any(f => f.ProductFamily.Handle == handle)) return;
        await Call<ProductFamilyResponse, CreateProductFamilyError>(
            () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null);
    }

    private static string Slug(string s)
    {
        var chars = s.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray();
        var slug = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "plan" : (slug.Length > 60 ? slug[..60] : slug);
    }

    // ---------------------------------------------------------------- admin: currency price

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3) throw new BillingException(400, "currency must be a 3-letter code.");
        if (price is null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        currency = currency.Trim().ToUpperInvariant();

        ProductResponse product;
        try { product = await CallRaw(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct)); }
        catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, "Plan not found."); }
        if (product.Product.ArchivedAt is not null) throw Conflict("The plan is archived.");
        var pricePointId = product.Product.DefaultProductPricePointId ?? throw Conflict("The plan has no default price point.");

        var site = await CallRaw(() => _client.Sites.ReadSite(cancellationToken: ct));
        if (string.Equals(site.Site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, "That is the site's primary currency; use the plan's own price.");
        if (site.Site.NonPrimaryCurrencies?.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)) != true)
            throw new BillingException(400, $"'{currency}' is not enabled as an additional currency on the billing site.");

        using var claim = Claim($"currency:{planId}:{currency}", "A price for this currency is being set.");
        var pp = await CallRaw(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = planId,
            PricePointId = pricePointId,
            CurrencyPrices = true
        }, cancellationToken: ct));
        if (pp.PricePoint.Type == PricePointType.Custom) throw Conflict("The plan's price point is custom and cannot carry currency prices.");

        var existing = pp.PricePoint.CurrencyPrices?.FirstOrDefault(c =>
            string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
        CurrencyPricesResponse res;
        if (existing?.Id is int existingId)
        {
            res = await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price.Value }]
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorArrayMapResponse1(out var b) ? Json(b.Errors) : null);
        }
        else
        {
            var whole = (int)decimal.Truncate(price.Value);
            res = await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = whole, Role = CurrencyPriceRole.Baseline }]
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorArrayMapResponse1(out var b) ? Json(b.Errors) : null);
            if (price.Value != whole && res.CurrencyPrices?.FirstOrDefault(c => c.Currency == currency)?.Id is int newId)
            {
                res = await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = newId, Price = (double)price.Value }]
                        }
                    }, cancellationToken: ct),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? Json(b.Errors) : null);
            }
        }
        var set = res.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        return new CurrencyPriceDto(planId, currency, (decimal)(set?.Price ?? (double)price.Value), set?.FormattedPrice);
    }

    // ---------------------------------------------------------------- admin: next billing date

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a valid calendar date in the form YYYY-MM-DD.");
        Subscription sub;
        try { sub = await ReadSubscriptionRaw(id, ct); }
        catch (BillingException ex) when (ex.Status == 404) { throw NotFound(); }
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw Conflict($"A subscription in state '{sub.State?.Value}' is not billing.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;
        if (day.Date <= today) throw new BillingException(400, "date must be in the future.");

        var target = new DateTimeOffset(day.Date.AddHours(12), offset);
        await Call<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null);

        var after = await ReadSubscriptionRaw(id, ct);
        if (after.CurrentPeriodEndsAt is null || after.CurrentPeriodEndsAt.Value.ToOffset(offset).Date != day.Date)
            throw new BillingException(502, $"Next billing date was not applied (Maxio reports {after.CurrentPeriodEndsAt:O}).");
        return await ToDto(after, ct);
    }
}
