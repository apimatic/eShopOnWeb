using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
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
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal Price, int? Interval, string? IntervalUnit, int BrandId, string Brand);
public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool Paid, long BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt, DateTimeOffset? OnHoldAt);
public record UsageEntry(long? Id, DateTimeOffset? CreatedAt, string? Quantity, string? Memo);
public record ComponentUsage(int ComponentId, string? Name, decimal TotalQuantity, IReadOnlyList<UsageEntry> Usages);
public record UsageDto(int SubscriptionId, string Date, decimal TotalQuantity, IReadOnlyList<ComponentUsage> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

/// <summary>All Maxio calls of the PublicApi. Maxio is the system of record; nothing is stored locally.</summary>
public class BillingService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 25;
    private const string FAMILY_PREFIX = "eshop-brand-";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly Converge _converge;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, Converge converge, ILogger<BillingService> logger)
    {
        _client = client;
        _brands = brands;
        _converge = converge;
        _logger = logger;
    }

    // ---------- error translation ----------

    private static BillingException Translate(int status, string? reason, Exception inner)
    {
        reason = string.IsNullOrWhiteSpace(reason) ? "Maxio refused the request." : reason;
        int mapped = status switch
        {
            401 or 403 => 502,
            429 => 503,
            >= 400 and < 500 => status,
            _ => 502,
        };
        if (status is 401 or 403) reason = "The billing system is not available right now.";
        return new BillingException(mapped, reason, inner);
    }

    private static string? RawText(ApiError e) =>
        e.TryGetRawError(out var raw) ? Truncate(raw.ReadAsString()) : null;

    private static string? Truncate(string? s) => s is { Length: > 500 } ? s[..500] : s;

    private static string? Join(ErrorListResponseModel? m) => m is null ? null : string.Join("; ", m.Errors);

    private static int AnswerStatus(ResponseDeserializationException ex) =>
        (int)ex.StatusCode >= 400 ? (int)ex.StatusCode : 502;

    private async Task<T> Run<T, TError>(Func<Task<T>> call, Func<TError, string?>? describe = null) where TError : ApiError
    {
        try { return await call(); }
        catch (ApiException<TError> ex) { throw Translate((int)ex.StatusCode, describe?.Invoke(ex.Error) ?? RawText(ex.Error), ex); }
        catch (ResponseDeserializationException ex) { throw Translate(AnswerStatus(ex), "Unreadable answer from the billing system.", ex); }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio call failed");
            throw new BillingException(502, "The billing system is not reachable right now.", ex);
        }
    }

    private async Task<T> RunRaw<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex)
        { throw Translate((int)ex.StatusCode, Truncate(ex.Error.ReadAsString()), ex); }
        catch (ResponseDeserializationException ex) { throw Translate(AnswerStatus(ex), "Unreadable answer from the billing system.", ex); }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio call failed");
            throw new BillingException(502, "The billing system is not reachable right now.", ex);
        }
    }

    private static Func<TError, string?> ListMsg<TError>(Func<TError, ErrorListResponseModel?> get) where TError : ApiError =>
        e => Join(get(e)) ?? RawText(e);

    /// <summary>Read that answers null on a 404.</summary>
    private async Task<T?> FindOrNull<T>(Func<Task<T>> call) where T : class
    {
        try { return await RunRaw(call); }
        catch (BillingException ex) when (ex.Status == 404) { return null; }
    }

    // ---------- identity ----------

    public static string CallerReference(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token does not identify a user.");
        return name.Trim().ToLowerInvariant();
    }

    // ---------- plans ----------

    private static string FamilyHandle(int brandId) => FAMILY_PREFIX + brandId.ToString(CultureInfo.InvariantCulture);

    private async Task<Dictionary<string, CatalogBrand>> BrandByFamily(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        return brands.ToDictionary(b => FamilyHandle(b.Id), b => b);
    }

    private static PlanDto ToPlan(Product p, CatalogBrand brand) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value, brand.Id, brand.Brand);

    public async Task<PlanList> ListPlans(CancellationToken ct)
    {
        var brands = await BrandByFamily(ct);
        var plans = new List<PlanDto>();
        bool truncated = false;
        for (int page = 1; ; page++)
        {
            if (page > MAX_PAGES) { truncated = true; break; }
            var rows = await RunRaw(() => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: ct));
            foreach (var row in rows)
            {
                var p = row.Product;
                if (p is null || p.ArchivedAt is not null || string.IsNullOrWhiteSpace(p.Handle)) continue;
                var fh = p.ProductFamily?.Handle;
                if (fh is null || !brands.TryGetValue(fh, out var brand)) continue;
                plans.Add(ToPlan(p, brand));
            }
            if (rows.Count < PER_PAGE) break;
        }
        return new PlanList(plans, truncated);
    }

    private async Task<PlanDto> RequireOfferedAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var list = await ListPlans(ct);
        var plan = list.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is null) throw new BillingException(422, $"'{handle}' is not a plan offered by this shop.");
        return plan;
    }

    private async Task<PlanDto> RequireOfferedByIdAsync(int planId, CancellationToken ct)
    {
        var list = await ListPlans(ct);
        var plan = list.Plans.FirstOrDefault(p => p.Id == planId);
        if (plan is null) throw new BillingException(404, $"Plan {planId} was not found.");
        return plan;
    }

    // ---------- customer / ownership ----------

    private async Task<Customer> EnsureCustomer(string reference, CancellationToken ct)
    {
        return await _converge.Once("cust:" + reference,
            async c => (await FindOrNull(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: c)))?.Customer,
            async c =>
            {
                var local = reference.Contains('@') ? reference[..reference.IndexOf('@')] : reference;
                var email = reference.Contains('@') ? reference : $"{local}@example.invalid";
                var resp = await Run<CustomerResponse, CreateCustomerError>(
                    () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = string.IsNullOrEmpty(local) ? "Shopper" : local, LastName = "-", Email = email, Reference = reference }
                        }
                    }, cancellationToken: c),
                    e => e.TryGetCustomerErrorResponseModel(out var m) ? Truncate(m.Errors is null ? null : System.Text.Json.JsonSerializer.Serialize(m.Errors)) : RawText(e));
                return resp.Customer ?? throw new BillingException(502, "Maxio returned no customer.");
            }, ct);
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var resp = await RunRaw(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return resp.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    /// <summary>Reads the subscription and refuses (404) unless it belongs to the caller.</summary>
    public async Task<Subscription> RequireOwned(string callerRef, int id, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSub(id, ct); }
        catch (BillingException ex) when (ex.Status is 404) { throw new BillingException(404, $"Subscription {id} was not found."); }
        if (!string.Equals(sub.Customer?.Reference?.Trim(), callerRef, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, $"Subscription {id} was not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        long balance = s.BalanceInCents ?? 0;
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, balance <= 0, balance,
            s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt, s.OnHoldAt);
    }

    // ---------- subscriptions ----------

    private static bool Live(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.FailedToCreate;

    public async Task<SubscriptionDto> Subscribe(string callerRef, string? handle, CancellationToken ct)
    {
        var plan = await RequireOfferedAsync(handle, ct);
        var site = (await RunRaw(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var customer = await EnsureCustomer(callerRef, ct);
        int customerId = customer.Id ?? throw new BillingException(502, "Maxio returned a customer without id.");

        async Task<Subscription?> Find(CancellationToken c)
        {
            var subs = await RunRaw(() => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: c));
            return subs.Select(r => r.Subscription).FirstOrDefault(s => s is not null && s.Product?.Handle == plan.Handle && Live(s));
        }

        var sub = await _converge.Once($"sub:{callerRef}:{plan.Handle}", Find, async c =>
        {
            var resp = await Run<SubscriptionResponse, CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription { ProductHandle = plan.Handle, CustomerId = customerId, PaymentCollectionMethod = method }
                    }
                }, cancellationToken: c),
                ListMsg<CreateSubscriptionError>(e => e.TryGetErrorListResponseModel(out var m) ? m : null));
            return resp.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        }, ct);
        return ToDto(sub);
    }

    public async Task<SubscriptionDto> Get(string callerRef, int id, CancellationToken ct) =>
        ToDto(await RequireOwned(callerRef, id, ct));

    private async Task<SubscriptionDto> Ensure(string callerRef, int id, Func<Subscription, bool> done, Func<Subscription, string?> refuse,
        Func<CancellationToken, Task> act, CancellationToken ct)
    {
        await RequireOwned(callerRef, id, ct);
        var sub = await _converge.Once($"subst:{id}",
            async c => { var s = await ReadSub(id, c); return done(s) ? s : null; },
            async c =>
            {
                var s = await ReadSub(id, c);
                if (refuse(s) is { } why) throw new BillingException(422, why);
                await act(c);
                return await ReadSub(id, c);
            }, ct);
        return ToDto(sub);
    }

    public Task<SubscriptionDto> Pause(string callerRef, int id, CancellationToken ct) =>
        Ensure(callerRef, id, s => s.State == SubscriptionState.OnHold,
            s => s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired ? "A canceled subscription cannot be paused." : null,
            c => Run<SubscriptionResponse, PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                ListMsg<PauseSubscriptionError>(e => e.TryGetErrorListResponseModel(out var m) ? m : null)), ct);

    public Task<SubscriptionDto> Resume(string callerRef, int id, CancellationToken ct) =>
        Ensure(callerRef, id, s => false,
            s => s.State == SubscriptionState.OnHold ? null : "Only a paused subscription can be resumed.",
            c => Run<SubscriptionResponse, ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                ListMsg<ResumeSubscriptionError>(e => e.TryGetErrorListResponseModel(out var m) ? m : null)), ct);

    public Task<SubscriptionDto> Cancel(string callerRef, int id, CancellationToken ct) =>
        Ensure(callerRef, id, s => s.State == SubscriptionState.Canceled, s => null,
            c => Run<SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                e => e.TryGetCancelSubscriptionErrorResponse(out var m) ? Truncate(m.ToString()) : RawText(e)), ct);

    private Task ReactivateCall(int id, CancellationToken c) =>
        Run<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) }
            }, cancellationToken: c),
            ListMsg<ReactivateSubscriptionError>(e => e.TryGetErrorListResponseModel(out var m) ? m : null));

    public Task<SubscriptionDto> Restart(string callerRef, int id, CancellationToken ct) =>
        Ensure(callerRef, id, s => false,
            s => s.State == SubscriptionState.Canceled ? null : "Only a canceled subscription can be restarted.",
            c => ReactivateCall(id, c), ct);

    public async Task<SubscriptionDto> Switch(string callerRef, int id, string? handle, CancellationToken ct)
    {
        var plan = await RequireOfferedAsync(handle, ct);
        await RequireOwned(callerRef, id, ct);
        var sub = await _converge.Once($"subsw:{id}:{plan.Handle}",
            async c =>
            {
                var s = await ReadSub(id, c);
                return s.Product?.Handle == plan.Handle && s.State != SubscriptionState.Canceled ? s : null;
            },
            async c =>
            {
                var s = await ReadSub(id, c);
                if (s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing)
                {
                    await Run<SubscriptionResponse, MigrateSubscriptionProductError>(
                        () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle } }
                        }, cancellationToken: c),
                        ListMsg<MigrateSubscriptionProductError>(e => e.TryGetErrorListResponseModel(out var m) ? m : null));
                }
                else
                {
                    if (s.Product?.Handle != plan.Handle)
                        await Run<SubscriptionResponse, UpdateSubscriptionError>(
                            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                            {
                                SubscriptionId = id,
                                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false } }
                            }, cancellationToken: c),
                            ListMsg<UpdateSubscriptionError>(e => e.TryGetErrorListResponseModel(out var m) ? m : null));
                    if (s.State == SubscriptionState.Canceled)
                        await ReactivateCall(id, c);
                }
                var after = await ReadSub(id, c);
                if (after.Product?.Handle != plan.Handle)
                    throw new BillingException(422, $"The subscription could not be moved to plan '{plan.Handle}'.");
                return after;
            }, ct);
        return ToDto(sub);
    }

    // ---------- usage ----------

    private static string? QuantityText(Usage u)
    {
        if (u.Quantity is null) return null;
        if (u.Quantity.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        if (u.Quantity.TryGetString(out var s)) return s;
        return null;
    }

    public async Task<UsageDto> UsageForDay(string callerRef, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "'date' is required in the format YYYY-MM-DD.");
        var sub = await RequireOwned(callerRef, id, ct);
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var until = since.AddDays(1);

        var comps = await RunRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component).Where(c => c is not null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId is not null).ToList();

        var result = new List<ComponentUsage>();
        bool truncated = false;
        foreach (var comp in metered)
        {
            int compId = comp!.ComponentId!.Value;
            var entries = new List<UsageEntry>();
            decimal total = 0;
            for (int page = 1; ; page++)
            {
                if (page > MAX_PAGES) { truncated = true; break; }
                var rows = await RunRaw(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = compId,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PER_PAGE,
                }, cancellationToken: ct));
                foreach (var row in rows)
                {
                    var u = row.Usage;
                    if (u?.CreatedAt is not { } at) continue;
                    var local = at.ToOffset(offset);
                    if (DateOnly.FromDateTime(local.DateTime) != day) continue;
                    var q = QuantityText(u);
                    if (decimal.TryParse(q, NumberStyles.Any, CultureInfo.InvariantCulture, out var qd)) total += qd;
                    entries.Add(new UsageEntry(u.Id, at, q, u.Memo));
                }
                if (rows.Count < PER_PAGE) break;
            }
            result.Add(new ComponentUsage(compId, comp.Name, total, entries));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result.Sum(r => r.TotalQuantity), result, truncated);
    }

    // ---------- admin ----------

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        return string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal? price, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "'name' is required.");
        if (price is null || price < 0) throw new BillingException(400, "'price' is required and must not be negative.");
        if (decimal.Round(price.Value, 2) != price.Value) throw new BillingException(400, "'price' can have at most 2 decimals.");
        if (brandId is null) throw new BillingException(400, "'brandId' is required.");
        var brand = (await _brands.ListAsync(ct)).FirstOrDefault(b => b.Id == brandId);
        if (brand is null) throw new BillingException(422, $"Brand {brandId} is not in the catalog.");
        var slug = Slug(name);
        if (slug.Length == 0) throw new BillingException(400, "'name' must contain letters or digits.");
        long cents = (long)decimal.Round(price.Value * 100m);
        var famHandle = FamilyHandle(brand.Id);
        var prodHandle = $"b{brand.Id}-{slug}";

        var family = await _converge.Once("fam:" + famHandle,
            async c =>
            {
                var list = await RunRaw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c));
                return list.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == famHandle);
            },
            async c =>
            {
                var resp = await Run<ProductFamilyResponse, CreateProductFamilyError>(
                    () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = famHandle } }
                    }, cancellationToken: c),
                    ListMsg<CreateProductFamilyError>(e => e.TryGetErrorListResponseModel(out var m) ? m : null));
                return resp.ProductFamily ?? throw new BillingException(502, "Maxio returned no product family.");
            }, ct);

        var product = await _converge.Once("plan:" + prodHandle,
            async c => (await FindOrNull(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = prodHandle }, cancellationToken: c)))?.Product,
            async c =>
            {
                var resp = await Run<ProductResponse, CreateProductError>(
                    () => _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = family.Id?.ToString(CultureInfo.InvariantCulture) ?? $"handle:{famHandle}",
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(), Description = name.Trim(), PriceInCents = cents, Interval = 1,
                                IntervalUnit = IntervalUnit.Month, Handle = prodHandle, RequireCreditCard = false,
                            }
                        }
                    }, cancellationToken: c),
                    ListMsg<CreateProductError>(e => e.TryGetErrorListResponseModel(out var m) ? m : null));
                return resp.Product ?? throw new BillingException(502, "Maxio returned no product.");
            }, ct);

        if (product.ProductFamily?.Handle != famHandle || product.PriceInCents != cents)
            throw new BillingException(409, $"A plan named '{name.Trim()}' already exists for this brand with different values.");
        return ToPlan(product, brand);
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "'currency' is required.");
        if (price is null || price <= 0) throw new BillingException(400, "'price' is required and must be positive.");
        var cur = currency.Trim().ToUpperInvariant();
        await RequireOfferedByIdAsync(planId, ct);
        var product = (await RunRaw(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product
            ?? throw new BillingException(502, "Maxio returned no product.");
        int ppId = product.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point.");
        var site = (await RunRaw(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (string.Equals(site.Currency, cur, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{cur} is the shop's primary currency; pick another currency.");
        if (site.NonPrimaryCurrencies is { Count: > 0 } && !site.NonPrimaryCurrencies.Contains(cur, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{cur} is not enabled for this shop. Enabled: {string.Join(", ", site.NonPrimaryCurrencies ?? new List<string>())}.");

        var done = await _converge.Once($"cur:{planId}:{cur}",
            async c => (await ReadCurrencyPrice(planId, ppId, cur, c)) is { } cp && (decimal?)cp.Price == price ? cp : null,
            async c =>
            {
                var existing = await ReadCurrencyPrice(planId, ppId, cur, c);
                if (existing is null)
                {
                    // The create call takes a whole number; an exact fractional price is set by the update below.
                    await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = ppId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = cur, Price = (int)decimal.Round(price.Value), Role = CurrencyPriceRole.Baseline } }
                            }
                        }, cancellationToken: c),
                        e => e.TryGetErrorArrayMapResponseModel(out var m) ? Truncate(m.Errors is null ? null : System.Text.Json.JsonSerializer.Serialize(m.Errors)) : RawText(e));
                    existing = await ReadCurrencyPrice(planId, ppId, cur, c);
                }
                if (existing?.Id is int curId && (decimal?)existing.Price != price)
                {
                    await Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = ppId,
                            Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = curId, Price = (double)price.Value } } }
                        }, cancellationToken: c),
                        e => e.TryGetErrorArrayMapResponseModel(out var m) ? Truncate(m.Errors is null ? null : System.Text.Json.JsonSerializer.Serialize(m.Errors)) : RawText(e));
                }
                return await ReadCurrencyPrice(planId, ppId, cur, c) ?? throw new BillingException(502, "Maxio did not return the new currency price.");
            }, ct);
        return new CurrencyPriceDto(planId, cur, (decimal)(done.Price ?? 0), done.FormattedPrice);
    }

    private async Task<CurrencyPrice?> ReadCurrencyPrice(int planId, int ppId, string cur, CancellationToken ct)
    {
        var pp = (await RunRaw(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = planId, PricePointId = ppId, CurrencyPrices = true
        }, cancellationToken: ct))).PricePoint;
        return pp.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, cur, StringComparison.OrdinalIgnoreCase) && p.Role == CurrencyPriceRole.Baseline);
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(date)) throw new BillingException(400, "'date' is required.");
        Subscription current;
        try { current = await ReadSub(id, ct); }
        catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, $"Subscription {id} was not found."); }
        var offset = current.CurrentPeriodEndsAt?.Offset ?? current.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        DateTimeOffset target;
        if (DateOnly.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            target = new DateTimeOffset(d.ToDateTime(new TimeOnly(12, 0)), offset);
        else if (!DateTimeOffset.TryParse(date.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out target))
            throw new BillingException(400, "'date' must be YYYY-MM-DD or an ISO-8601 timestamp.");
        if (target <= DateTimeOffset.UtcNow) throw new BillingException(422, "The next billing date must be in the future.");
        if (!(current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing || current.State == SubscriptionState.PastDue))
            throw new BillingException(422, $"A subscription in state '{current.State?.Value}' is not billed; its next billing date cannot be set.");

        var sub = await _converge.Once($"nbd:{id}:{target:O}",
            async c => { var s = await ReadSub(id, c); return s.CurrentPeriodEndsAt == target ? s : null; },
            async c =>
            {
                await Run<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                    }, cancellationToken: c),
                    ListMsg<UpdateSubscriptionError>(e => e.TryGetErrorListResponseModel(out var m) ? m : null));
                var s = await ReadSub(id, c);
                if (s.CurrentPeriodEndsAt != target)
                    throw new BillingException(502, $"Maxio did not apply the date; it reports {s.CurrentPeriodEndsAt:O}.");
                return s;
            }, ct);
        return ToDto(sub);
    }
}
