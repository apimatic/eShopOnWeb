using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string Handle, string Name, decimal Price, string? Currency, int Interval,
    string IntervalUnit, int BrandId, string Brand);

public record SubscriptionDto(int Id, string? State, bool Paid, long? BalanceInCents, int? PlanId, string? PlanHandle,
    string? PlanName, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt);

public record UsageItemDto(long? Id, DateTimeOffset? CreatedAt, string? Quantity, string? Memo);
public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, IReadOnlyList<UsageItemDto> Usages, decimal? Total);
public record UsageDayDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

/// <summary>All Maxio calls of the billing features. Maxio is the system of record: nothing is stored locally.</summary>
public class BillingService
{
    private const int MaxPages = 50;
    private const string FamilyPrefix = "eshop-brand-";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly Converge _converge;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient maxio, IReadRepository<CatalogBrand> brands, Converge converge,
        ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _brands = brands;
        _converge = converge;
        _logger = logger;
    }

    // ---------------------------------------------------------------- error boundary

    /// <summary>Runs the call on the call budget and converts every SDK failure into a 4xx/5xx BillingException.</summary>
    private async Task<T> Guard<T>(bool write, CancellationToken ct, Func<CancellationToken, Task<T>> call)
    {
        // a write must not be cut by the caller hanging up: it runs on the budget alone
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(503, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new BillingException(502, "The billing provider credentials are missing or were rejected.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing provider did not answer in time.");
        }
    }

    private BillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered {Status} to {Method} {Uri}", status, ex.Method, ex.RequestUri);
        var reason = Reason(ex);
        return status switch
        {
            401 or 403 => new BillingException(502, "The billing provider refused the application's credentials.", ex),
            429 => new BillingException(503, "The billing provider is busy; try again shortly.", ex),
            404 => new BillingException(404, reason ?? "Not found.", ex),
            >= 400 and < 500 => new BillingException(status == 400 ? 422 : status, reason ?? $"The billing provider refused the request (HTTP {status}).", ex),
            _ => new BillingException(502, "The billing provider failed to process the request.", ex),
        };
    }

    private static string? Reason(ApiException ex)
    {
        static string? FromList(ErrorListResponse1? l) => l is { Errors.Count: > 0 } ? string.Join("; ", l.Errors) : null;
        static string? FromMap(ErrorArrayMapResponse1? m) =>
            m?.Errors is { Count: > 0 } ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null;
        static string? Raw(RawError r)
        {
            var s = r.ReadAsString();
            return string.IsNullOrWhiteSpace(s) ? null : (s.Length > 300 ? s[..300] : s);
        }

        switch (ex)
        {
            case ApiException<RawError> r: return Raw(r.Error);
            case ApiException<CreateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var l1) ? FromList(l1) : null;
            case ApiException<UpdateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var l2) ? FromList(l2) : null;
            case ApiException<PauseSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var l3) ? FromList(l3) : null;
            case ApiException<ResumeSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var l4) ? FromList(l4) : null;
            case ApiException<ReactivateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var l5) ? FromList(l5) : null;
            case ApiException<MigrateSubscriptionProductError> e: return e.Error.TryGetErrorListResponse1(out var l6) ? FromList(l6) : null;
            case ApiException<CreateProductError> e: return e.Error.TryGetErrorListResponse1(out var l7) ? FromList(l7) : null;
            case ApiException<CreateProductFamilyError> e: return e.Error.TryGetErrorListResponse1(out var l8) ? FromList(l8) : null;
            case ApiException<CreateProductCurrencyPricesError> e: return e.Error.TryGetErrorArrayMapResponse1(out var m1) ? FromMap(m1) : null;
            case ApiException<UpdateProductCurrencyPricesError> e: return e.Error.TryGetErrorArrayMapResponse1(out var m2) ? FromMap(m2) : null;
            case ApiException<CancelSubscriptionError> e: return e.Error.TryGetRawError(out var raw) ? Raw(raw) : null;
            case ApiException<CreateCustomerError> e: return e.Error.TryGetRawError(out var raw2) ? Raw(raw2) : "The billing provider refused to create the customer.";
            default: return null;
        }
    }

    private static bool IsNotFound(ApiException ex) => ex.StatusCode == System.Net.HttpStatusCode.NotFound;

    // ---------------------------------------------------------------- plans

    private sealed record Offered(Product Product, int BrandId, string BrandName);

    private async Task<Dictionary<int, string>> BrandsAsync(CancellationToken ct) =>
        (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);

    private static int? BrandIdOfFamily(Product p)
    {
        var h = p.ProductFamily?.Handle;
        if (h is null || !h.StartsWith(FamilyPrefix, StringComparison.Ordinal)) return null;
        return int.TryParse(h[FamilyPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    private async Task<List<Offered>> OfferedAsync(CancellationToken ct)
    {
        var brands = await BrandsAsync(ct);
        var result = new List<Offered>();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) throw new BillingException(502, "The plan list is too large to read completely.");
            var items = await _maxio.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = 200 }, cancellationToken: ct);
            if (items.Count == 0) break;
            foreach (var item in items)
            {
                var p = item.Product;
                if (p is null || p.ArchivedAt is not null || p.Handle is null || p.Id is null) continue;
                if (BrandIdOfFamily(p) is { } bid && brands.TryGetValue(bid, out var bname))
                    result.Add(new Offered(p, bid, bname));
            }
            if (items.Count < 200) break;
        }
        return result;
    }

    private static PlanDto ToDto(Offered o, string? currency) => new(
        o.Product.Id!.Value, o.Product.Handle!, o.Product.Name ?? o.Product.Handle!,
        (o.Product.PriceInCents ?? 0) / 100m, currency, o.Product.Interval ?? 1,
        o.Product.IntervalUnit?.Value ?? "month", o.BrandId, o.BrandName);

    private async Task<string?> PrimaryCurrencyAsync(CancellationToken ct) =>
        (await _maxio.Sites.ReadSite(cancellationToken: ct)).Site.Currency;

    public Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct) => Guard<IReadOnlyList<PlanDto>>(false, ct, async t =>
    {
        var currency = await PrimaryCurrencyAsync(t);
        return (await OfferedAsync(t)).Select(o => ToDto(o, currency)).ToList();
    });

    private async Task<Offered> RequireOfferedByHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var found = (await OfferedAsync(ct)).FirstOrDefault(o => string.Equals(o.Product.Handle, handle.Trim(), StringComparison.Ordinal));
        return found ?? throw new BillingException(404, $"Plan '{handle}' is not one of the plans on offer.");
    }

    // ---------------------------------------------------------------- admin: plans

    private static string Slug(string s)
    {
        var slug = Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length == 0 ? "plan" : slug;
    }

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? price, string? brand, int? brandId, CancellationToken ct) =>
        Guard(true, ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
            if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price.Value)
                throw new BillingException(400, "The monthly price must be greater than zero with at most two decimals.");

            var brands = await BrandsAsync(t);
            int? bid = brandId;
            if (bid is null && !string.IsNullOrWhiteSpace(brand))
            {
                var byName = brands.Where(b => string.Equals(b.Value, brand.Trim(), StringComparison.OrdinalIgnoreCase)).Select(b => (int?)b.Key).FirstOrDefault();
                bid = byName ?? (int.TryParse(brand, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null);
            }
            if (bid is null || !brands.TryGetValue(bid.Value, out var brandName))
                throw new BillingException(400, "The brand must be one of the brands in the shop's catalog.");

            var priceInCents = (long)decimal.Round(price.Value * 100m);
            var familyHandle = FamilyPrefix + bid.Value.ToString(CultureInfo.InvariantCulture);
            var handle = $"eshop-{bid.Value}-{Slug(name)}";
            var currency = await PrimaryCurrencyAsync(t);
            var brandIdValue = bid.Value;

            async Task<Offered?> Find(CancellationToken c)
            {
                try
                {
                    var p = (await _maxio.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c)).Product;
                    if (p is null || p.ArchivedAt is not null) return null;
                    if (p.PriceInCents != priceInCents)
                        throw new BillingException(409, $"A plan '{p.Name}' with handle '{handle}' already exists with a different price.");
                    return new Offered(p, brandIdValue, brandName);
                }
                catch (ApiException ex) when (IsNotFound(ex)) { return null; }
            }

            var created = await _converge.Once($"plan:{handle}", Find, async c =>
            {
                var familyId = await EnsureFamilyAsync(familyHandle, brandName, c);
                var resp = await _maxio.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = $"{name.Trim()} subscription ({brandName})",
                            Handle = handle,
                            PriceInCents = priceInCents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        }
                    }
                }, cancellationToken: c);
                return new Offered(resp.Product!, brandIdValue, brandName);
            }, t);
            return ToDto(created, currency);
        });

    private async Task<int> EnsureFamilyAsync(string handle, string name, CancellationToken ct)
    {
        async Task<ProductFamily?> Find(CancellationToken c)
        {
            var all = await _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c);
            return all.Select(f => f.ProductFamily).FirstOrDefault(f => f is not null && f.Handle == handle && f.ArchivedAt is null);
        }
        var fam = await _converge.Once($"family:{handle}", Find, async c =>
        {
            var r = await _maxio.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = $"eShop brand {name}", Handle = handle }
                }
            }, cancellationToken: c);
            return r.ProductFamily!;
        }, ct);
        return fam.Id!.Value;
    }

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) =>
        Guard(true, ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "A currency is required.");
            if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price.Value)
                throw new BillingException(400, "The price must be greater than zero with at most two decimals.");
            var code = currency.Trim().ToUpperInvariant();

            Product? product;
            try { product = (await _maxio.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product; }
            catch (ApiException ex) when (IsNotFound(ex)) { product = null; }
            var brands = await BrandsAsync(t);
            if (product is null || product.ArchivedAt is not null || BrandIdOfFamily(product) is not { } bid || !brands.ContainsKey(bid))
                throw new BillingException(404, $"Plan {planId} is not one of the plans on offer.");

            var site = (await _maxio.Sites.ReadSite(cancellationToken: t)).Site;
            if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(400, $"{code} is the plan's own currency; its price is the plan price.");
            if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
                throw new BillingException(400, $"{code} is not a currency this shop prices in. Supported: {(site.NonPrimaryCurrencies is { Count: > 0 } ? string.Join(", ", site.NonPrimaryCurrencies) : "none are configured on the billing site")}.");

            var pricePointId = product.DefaultProductPricePointId
                ?? throw new BillingException(422, "The plan has no default price point.");

            async Task<CurrencyPrice?> Stored(CancellationToken c)
            {
                var pp = (await _maxio.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(planId),
                    PricePointId = PricePointIdModel.Int(pricePointId),
                    CurrencyPrices = true
                }, cancellationToken: c)).PricePoint;
                return pp?.CurrencyPrices?.FirstOrDefault(cp => string.Equals(cp.Currency, code, StringComparison.OrdinalIgnoreCase));
            }

            var wanted = (double)price.Value;
            var existing = await Stored(t);
            if (existing is null)
            {
                await _converge.Once($"currency:{planId}:{code}", async c => (await Stored(c)) is { } s && s.Price == wanted ? s : null, async c =>
                {
                    var r = await _maxio.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)Math.Round(wanted), Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: c);
                    return r.CurrencyPrices.First(cp => string.Equals(cp.Currency, code, StringComparison.OrdinalIgnoreCase));
                }, t);
                existing = await Stored(t);
            }
            if (existing is not null && existing.Price != wanted)
            {
                await _maxio.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id!.Value, Price = wanted }] }
                }, cancellationToken: t);
                existing = await Stored(t);
            }
            if (existing is null || existing.Price != wanted)
                throw new BillingException(422, $"The billing provider did not store {price} {code} for this plan" +
                    (product.UseSiteExchangeRate == true ? " (the plan converts its price with the site exchange rate)." : "."));
            return new CurrencyPriceDto(planId, code, price.Value);
        });

    // ---------------------------------------------------------------- customers & subscriptions

    private async Task<Customer> CustomerFor(string user, CancellationToken ct) =>
        await _converge.Once($"customer:{user.ToLowerInvariant()}", async c =>
        {
            try
            {
                var cust = (await _maxio.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: c)).Customer;
                return cust is not null && string.Equals(cust.Reference, user, StringComparison.OrdinalIgnoreCase) ? cust : null;
            }
            catch (ApiException ex) when (IsNotFound(ex)) { return null; }
        }, async c =>
        {
            var local = user.Split('@')[0];
            var email = user.Contains('@') ? user : $"{local}@eshoponweb.example";
            var r = await _maxio.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = user }
                }
            }, cancellationToken: c);
            return r.Customer!;
        }, ct);

    private static readonly SubscriptionState[] DeadStates =
        { SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate };

    private static bool Is(SubscriptionState? s, params SubscriptionState[] states) => s is not null && states.Any(x => x == s);

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct) =>
        Guard(true, ct, async t =>
        {
            var plan = await RequireOfferedByHandle(planHandle, t);
            var customer = await CustomerFor(user, t);
            var handle = plan.Product.Handle!;
            var sub = await _converge.Once($"subscribe:{user.ToLowerInvariant()}:{handle}", async c =>
            {
                var list = await _maxio.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: c);
                return list.Select(x => x.Subscription).FirstOrDefault(s => s is not null && s.Product?.Handle == handle && !Is(s.State, DeadStates));
            }, async c =>
            {
                var site = (await _maxio.Sites.ReadSite(cancellationToken: c)).Site;
                var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
                var r = await _maxio.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customer.Id!.Value,
                            PaymentCollectionMethod = method
                        }
                    }
                }, cancellationToken: c);
                return r.Subscription!;
            }, t);
            return await ToDto(sub, t);
        });

    private async Task<Subscription> LoadOwned(string user, int id, CancellationToken ct)
    {
        Subscription? sub;
        try { sub = (await _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription; }
        catch (ApiException ex) when (IsNotFound(ex)) { sub = null; }
        if (sub is null || !string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, $"Subscription {id} was not found.");
        return sub;
    }

    private async Task<Subscription> Reload(int id, CancellationToken ct) =>
        (await _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription!;

    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is > 0) return false;
        if (Is(sub.State, SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure)) return false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) throw new BillingException(502, "The invoice list is too large to read completely.");
            var resp = await _maxio.Invoices.ListInvoices(new ListInvoicesRequest { SubscriptionId = sub.Id, Page = page, PerPage = 200 }, cancellationToken: ct);
            foreach (var inv in resp.Invoices)
            {
                if (!Is2(inv.Status, InvoiceStatus.Open, InvoiceStatus.Pending, InvoiceStatus.Processing)) continue;
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            }
            if (resp.Invoices.Count < 200) break;
        }
        return true;
    }

    private static bool Is2(InvoiceStatus? s, params InvoiceStatus[] states) => s is not null && states.Any(x => x == s);

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct) => new(
        s.Id!.Value, s.State?.Value, await IsPaid(s, ct), s.BalanceInCents, s.Product?.Id, s.Product?.Handle,
        s.Product?.Name, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);

    public Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken ct) => Guard(false, ct, async t =>
        await ToDto(await LoadOwned(user, id, t), t));

    // pause / resume / cancel / restart: find by state, write, re-find (Converge)
    private Task<SubscriptionDto> Transition(string verb, string user, int id, CancellationToken ct,
        Func<Subscription, bool> done, Func<Subscription, bool> allowed, string conflict,
        Func<CancellationToken, Task<Subscription>> write) =>
        Guard(true, ct, async t =>
        {
            var current = await LoadOwned(user, id, t);
            if (!done(current) && !allowed(current))
                throw new BillingException(409, $"{conflict} (the subscription is {current.State?.Value}).");
            await _converge.Once($"{verb}:{id}", async c =>
            {
                var s = await Reload(id, c);
                return done(s) ? s : null;
            }, write, t);
            return await ToDto(await Reload(id, t), t);
        });

    private static readonly SubscriptionState[] LiveStates =
        { SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure, SubscriptionState.Assessing, SubscriptionState.Pending, SubscriptionState.Unpaid };

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) =>
        Transition("pause", user, id, ct,
            s => Is(s.State, SubscriptionState.OnHold, SubscriptionState.Paused),
            s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure),
            "Only an active subscription can be paused",
            async c => (await _maxio.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)).Subscription!);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) =>
        Transition("resume", user, id, ct,
            s => Is(s.State, LiveStates),
            s => Is(s.State, SubscriptionState.OnHold, SubscriptionState.Paused),
            "Only a paused subscription can be resumed",
            async c => (await _maxio.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)).Subscription!);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) =>
        Transition("cancel", user, id, ct,
            s => Is(s.State, SubscriptionState.Canceled),
            s => !Is(s.State, SubscriptionState.Expired, SubscriptionState.FailedToCreate),
            "This subscription can no longer be cancelled",
            async c => (await _maxio.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)).Subscription!);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) =>
        Transition("restart", user, id, ct,
            s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure, SubscriptionState.Assessing),
            s => Is(s.State, SubscriptionState.Canceled),
            "Only a cancelled subscription can be restarted",
            async c => (await _maxio.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true }
            }, cancellationToken: c)).Subscription!);

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct) =>
        Guard(true, ct, async t =>
        {
            var plan = await RequireOfferedByHandle(planHandle, t);
            var target = plan.Product.Handle!;
            var current = await LoadOwned(user, id, t);
            await _converge.Once($"switch:{id}:{target}", async c =>
            {
                var s = await Reload(id, c);
                return s.Product?.Handle == target ? s : null;
            }, async c =>
            {
                if (Is(current.State, SubscriptionState.Active, SubscriptionState.Trialing))
                    return (await _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = target }
                        }
                    }, cancellationToken: c)).Subscription!;
                return (await _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } }
                }, cancellationToken: c)).Subscription!;
            }, t);
            return await ToDto(await Reload(id, t), t);
        });

    // ---------------------------------------------------------------- usage

    public Task<UsageDayDto> UsageAsync(string user, int id, string? date, CancellationToken ct) => Guard(false, ct, async t =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        await LoadOwned(user, id, t);

        var comps = await _maxio.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
        var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);
        var result = new List<ComponentUsageDto>();
        foreach (var comp in comps.Select(c => c.Component).Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent))
        {
            var usages = new List<UsageItemDto>();
            decimal total = 0; var numeric = true;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) throw new BillingException(502, "The usage list is too large to read completely.");
                var rows = await _maxio.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(comp!.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = 200
                }, cancellationToken: t);
                foreach (var u in rows.Select(r => r.Usage).Where(u => u?.CreatedAt is not null))
                {
                    if (u!.CreatedAt!.Value.Date != day.Date) continue; // the day in the site's own time zone
                    string? q = null;
                    if (u.Quantity is { } qq) q = qq.TryGetInt(out var qi) ? qi.ToString(CultureInfo.InvariantCulture) : qq.TryGetString(out var qs) ? qs : null;
                    if (decimal.TryParse(q, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) total += d; else numeric = false;
                    usages.Add(new UsageItemDto(u.Id, u.CreatedAt, q, u.Memo));
                }
                if (rows.Count < 200) break;
            }
            result.Add(new ComponentUsageDto(comp!.ComponentId!.Value, comp.Name, comp.UnitName, usages, numeric ? total : null));
        }
        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    });

    // ---------------------------------------------------------------- admin: next billing date

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) => Guard(true, ct, async t =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        if (day.Date <= DateTime.UtcNow.Date) throw new BillingException(400, "The next billing date must be in the future.");

        Subscription sub;
        try { sub = await Reload(id, t); }
        catch (ApiException ex) when (IsNotFound(ex)) { throw new BillingException(404, $"Subscription {id} was not found."); }
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure))
            throw new BillingException(409, $"A {sub.State?.Value} subscription is not billed again, so it has no next billing date to set.");

        var offset = (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, offset);
        bool Matches(Subscription s) => (s.NextAssessmentAt ?? s.CurrentPeriodEndsAt)?.Date == day.Date;

        var result = await _converge.Once($"nextbilling:{id}:{date}", async c =>
        {
            var s = await Reload(id, c);
            return Matches(s) ? s : null;
        }, async c =>
        {
            await _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: c);
            return await Reload(id, c);
        }, t);
        if (!Matches(result))
            throw new BillingException(422, "The billing provider did not move the next billing date to the requested day.");
        return await ToDto(result, t);
    });
}
