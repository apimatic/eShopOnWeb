using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public sealed partial class MaxioBillingService
{
    private const int MaxUsagePages = 20;
    private const int MaxPricePointPages = 5;

    // ---------------------------------------------------------------- usage for a day

    private static decimal Qty(Usage u)
    {
        var q = u.Quantity;
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    public async Task<UsageDto> UsageForDay(string user, int id, DateOnly day, CancellationToken ct)
    {
        await ReadOwned(id, user, ct);
        var comps = await B("ListSubscriptionComponents", async () => await _c.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        // The site time zone is not exposed, so ask for a widened window and keep records created on that local date.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var result = new List<UsageComponentDto>();
        var anyCut = false;
        foreach (var cr in comps)
        {
            var comp = cr.Component;
            if (comp?.ComponentId is not { } cid || comp.Kind != ComponentKind.MeteredComponent) continue;
            var records = new List<UsageRecordDto>();
            var cut = true;
            for (var page = 1; page <= MaxUsagePages; page++)
            {
                var current = page;
                var batch = await B("ListUsages", async () => await _c.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = ComponentIdCloneComponentPricePoint.Int(cid),
                        SinceDate = since,
                        UntilDate = until,
                        Page = current,
                        PerPage = 200
                    }, cancellationToken: ct));
                foreach (var ur in batch)
                {
                    var u = ur.Usage;
                    if (u?.CreatedAt is not { } at) continue;
                    if (DateOnly.FromDateTime(at.DateTime) != day) continue;
                    records.Add(new UsageRecordDto(u.Id, Qty(u), at, u.Memo));
                }
                if (batch.Count < 200) { cut = false; break; }
            }
            anyCut |= cut;
            result.Add(new UsageComponentDto(cid, comp.Name, records.Sum(r => r.Quantity), records, cut));
        }
        return new UsageDto(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyCut);
    }

    // ---------------------------------------------------------------- staff

    private async Task<ProductFamily> FamilyFor(CatalogBrand brand, CancellationToken ct)
    {
        var handle = BRAND_FAMILY_PREFIX + brand.Id.ToString(CultureInfo.InvariantCulture);
        return await _converge.Once("family:" + brand.Id,
            async c =>
            {
                var list = await B("ListProductFamilies", async () => await _c.ProductFamilies.ListProductFamilies(
                    new ListProductFamiliesRequest(), cancellationToken: c));
                return list.Select(f => f.ProductFamily).FirstOrDefault(f => f is not null && f.Handle == handle && f.ArchivedAt is null);
            },
            async c => (await A("CreateProductFamily", async () => await _c.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand ?? handle, Handle = handle }
                    }
                }, cancellationToken: c),
                (CreateProductFamilyError e) => L(e.TryGetErrorListResponseModel(out var m), m))).ProductFamily
                ?? throw new BillingException(502, "The billing system returned no product family."), ct);
    }

    public async Task<PlanDto> AddPlan(string? name, decimal? monthlyPrice, CatalogBrand brand,
        IReadOnlyList<CatalogBrand> brands, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(422, "A plan name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0) throw new BillingException(422, "monthlyPrice must be greater than zero.");
        if (decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value) throw new BillingException(422, "monthlyPrice can have at most 2 decimal places.");
        var cents = (long)(monthlyPrice.Value * 100m);
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(422, "The plan name must contain letters or digits.");
        var family = await FamilyFor(brand, ct);

        var product = await _converge.Once($"plan:{brand.Id}:{handle}",
            async c =>
            {
                try
                {
                    var r = await B("ReadProductByHandle", async () => await _c.Products.ReadProductByHandle(
                        new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c));
                    return r.Product;
                }
                catch (BillingException e) when (NotFound(e)) { return null; }
            },
            async c => (await A("CreateProduct", async () => await _c.Products.CreateProduct(
                new CreateProductRequest
                {
                    ProductFamilyId = family.Id?.ToString(CultureInfo.InvariantCulture) ?? "handle:" + family.Handle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month
                        }
                    }
                }, cancellationToken: c),
                (CreateProductError e) => L(e.TryGetErrorListResponseModel(out var m), m))).Product
                ?? throw new BillingException(502, "The billing system returned no product."), ct);
        if (BrandIdOf(product) != brand.Id || product.PriceInCents != cents || product.ArchivedAt is not null)
            throw new BillingException(409, $"A plan with the handle '{handle}' already exists in the billing system with different details.");
        return ToPlan(product, brand.Id, brands);
    }

    /// <summary>The offered plan's product (only plans this shop offers are priced).</summary>
    private async Task<Product> OfferedProduct(int planId, IReadOnlyList<CatalogBrand> brands, CancellationToken ct)
    {
        var offered = await OfferedPlans(brands, ct);
        var plan = offered.Plans.FirstOrDefault(p => p.Id == planId);
        if (plan is null)
        {
            if (offered.Truncated) throw new BillingException(503, "The plan catalog is too large to verify that plan.");
            throw new BillingException(404, "Plan not found.");
        }
        return (await B("ReadProductByHandle", async () => await _c.Products.ReadProductByHandle(
            new ReadProductByHandleRequest { ApiHandle = plan.Handle }, cancellationToken: ct))).Product
            ?? throw new BillingException(404, "Plan not found.");
    }

    private async Task<ProductPricePoint> DefaultPricePoint(Product prod, CancellationToken ct)
    {
        for (var page = 1; page <= MaxPricePointPages; page++)
        {
            var current = page;
            var r = await B("ListProductPricePoints", async () => await _c.ProductPricePoints.ListProductPricePoints(
                new ListProductPricePointsRequest
                {
                    ProductId = ProductId.Int(prod.Id ?? 0),
                    CurrencyPrices = true,
                    Page = current,
                    PerPage = 200
                }, cancellationToken: ct));
            var pp = r.PricePoints.FirstOrDefault(x => x.Id == prod.DefaultProductPricePointId);
            if (pp is not null) return pp;
            if (r.PricePoints.Count < 200) break;
        }
        throw new BillingException(502, "The plan's default price point could not be found.");
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price,
        IReadOnlyList<CatalogBrand> brands, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
            throw new BillingException(422, "currency must be a 3-letter ISO currency code.");
        if (price is null || price <= 0) throw new BillingException(422, "price must be greater than zero.");
        if (decimal.Round(price.Value, 2) != price.Value) throw new BillingException(422, "price can have at most 2 decimal places.");
        var cur = currency.Trim().ToUpperInvariant();

        var site = (await B("ReadSite", async () => await _c.Sites.ReadSite(cancellationToken: ct))).Site;
        var primary = site?.Currency?.ToUpperInvariant();
        if (cur == primary) throw new BillingException(422, $"{cur} is the site's primary currency; the plan's own price is its price in {cur}.");
        // Currencies not defined on the site are refused by Maxio itself (422 with its reason).

        var product = await OfferedProduct(planId, brands, ct);

        async Task<(int? CurrencyPriceId, double? Price, int PricePointId)> Find(CancellationToken c)
        {
            var pp = await DefaultPricePoint(product, c);
            var cp = pp.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, cur, StringComparison.OrdinalIgnoreCase) && x.Role == CurrencyPriceRole.Baseline);
            return (cp?.Id, cp?.Price, pp.Id ?? 0);
        }

        async Task UpdatePrice(int pricePointId, int currencyPriceId, CancellationToken c) =>
            await A("UpdateProductCurrencyPrices", async () => await _c.ProductPricePoints.UpdateProductCurrencyPrices(
                new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price.Value }]
                    }
                }, cancellationToken: c),
                (UpdateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponseModel(out var m) ? m : null);

        await _converge.Once($"currency:{planId}:{cur}",
            async c =>
            {
                var f = await Find(c);
                return f.Price is { } p && (decimal)p == price ? new object() : null;
            },
            async c =>
            {
                var f = await Find(c);
                if (f.CurrencyPriceId is { } cpid)
                {
                    await UpdatePrice(f.PricePointId, cpid, c);
                }
                else
                {
                    await A("CreateProductCurrencyPrices", async () => await _c.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = f.PricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = [new CreateProductCurrencyPrice
                                {
                                    Currency = cur,
                                    Price = (int)decimal.Round(price.Value, MidpointRounding.AwayFromZero),
                                    Role = CurrencyPriceRole.Baseline
                                }]
                            }
                        }, cancellationToken: c),
                        (CreateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponseModel(out var m) ? m : null);
                    var g = await Find(c);
                    if (g.Price is { } gp && (decimal)gp != price && g.CurrencyPriceId is { } id2)
                        await UpdatePrice(g.PricePointId, id2, c);
                }
                var check = await Find(c);
                if (check.Price is not { } p || (decimal)p != price)
                    throw new BillingException(502, "The billing system did not record the requested currency price.");
                return new object();
            }, ct);
        return new CurrencyPriceDto(planId, cur, price.Value);
    }

    private static bool BillsOn(Subscription s, DateOnly date) =>
        (s.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.DateTime) == date)
        || (s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == date);

    public async Task<NextBillingDateDto> SetNextBillingDate(int id, DateOnly date, CancellationToken ct)
    {
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(422, "The next billing date must be in the future.");
        var s = await ReadSub(id, ct);
        if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"The billing date of a subscription in state '{s.State?.Value}' cannot be set.");
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var done = await _converge.Once($"nbd:{id}:{date:yyyy-MM-dd}",
            async c => (await ReadSub(id, c)) is { } r && BillsOn(r, date) ? r : null,
            async c =>
            {
                await A("UpdateSubscription", async () => await _c.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                    }, cancellationToken: c),
                    (UpdateSubscriptionError e) => L(e.TryGetErrorListResponseModel(out var x), x));
                var r = await ReadSub(id, c);
                if (!BillsOn(r, date)) throw new BillingException(502, "The billing system did not record the requested billing date.");
                return r;
            }, ct);
        return new NextBillingDateDto(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), done.NextAssessmentAt, done.CurrentPeriodEndsAt);
    }
}
