using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;
using MaxioProductFamily = MaxioAdvancedBilling.Models.ProductFamily;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public partial class BillingService
{
    private static bool TryDate(string? text, out DateTime date) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    /// <summary>Maxio returns timestamps in the site's zone; the day a shopper picks is a day in that zone.</summary>
    private static TimeSpan SiteOffset(Subscription s) =>
        (s.CurrentPeriodStartedAt ?? s.CurrentPeriodEndsAt ?? s.CreatedAt)?.Offset ?? TimeSpan.Zero;

    // ---------- usage for a day ----------

    public Task<UsageDto> UsageForDay(string user, int id, string? date, CancellationToken ct) => Run(async c =>
    {
        if (!TryDate(date, out var day)) throw new BillingException(400, "date must be a calendar date written YYYY-MM-DD.");
        var sub = await OwnedSub(user, id, c);
        var offset = SiteOffset(sub);
        var from = new DateTimeOffset(day, offset);
        var until = from.AddDays(1);

        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c);
        var result = new List<ComponentUsageDto>();
        var truncated = false;
        foreach (var comp in components.Select(x => x.Component).Where(x => x != null && x.Kind == ComponentKind.MeteredComponent && x.ComponentId != null))
        {
            var rows = new List<UsageRowDto>();
            const int perPage = 200, maxPages = 50;
            for (var page = 1; ; page++)
            {
                var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdCloneComponentPricePoint.Int(comp!.ComponentId!.Value),
                    SinceDate = from,
                    UntilDate = until,
                    Page = page,
                    PerPage = perPage
                }, cancellationToken: c);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is { } at && (at < from || at >= until)) continue;
                    rows.Add(new UsageRowDto(u.Id, Quantity(u), u.Memo, u.CreatedAt));
                }
                if (batch.Count < perPage) break;
                if (page >= maxPages) { truncated = true; break; }
            }
            result.Add(new ComponentUsageDto(comp!.ComponentId, comp.ComponentHandle, comp.Name, comp.UnitName, rows.Sum(r => r.Quantity), rows));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }, ct, false);

    private static decimal Quantity(Usage u)
    {
        var q = u.Quantity;
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------- staff: new plan ----------

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, string? description, CancellationToken ct) => Run(async c =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice must be greater than zero with at most two decimal places.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required and must be one of the catalog brands.");

        // The brand must be a row of the shop's catalog; the family is derived from that row, never from request text.
        var brands = await _brands.ListAsync();
        var row = int.TryParse(brand, out var brandId)
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (row is null) throw new BillingException(400, $"'{brand}' is not a brand in the catalog.");

        var familyHandle = FamilyPrefix + row.Id;
        var family = await _converge.Once("family:" + row.Id,
            async t =>
            {
                var list = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
                return list.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.Handle == familyHandle);
            },
            async t => (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = row.Brand, Handle = familyHandle } }
            }, cancellationToken: t)).ProductFamily!, c);

        var cents = (long)(monthlyPrice.Value * 100);
        var productHandle = $"eshop-{row.Id}-{Slug(name)}";
        var product = await _converge.Once("plan:" + productHandle,
            async t =>
            {
                try
                {
                    var p = (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = productHandle }, cancellationToken: t)).Product;
                    if (p.PriceInCents != cents)
                        throw new BillingException(409, $"A plan named '{name}' already exists for brand '{row.Brand}' with a different price.");
                    return p;
                }
                catch (Exception ex) when (Status(ex, 404)) { return null; }
            },
            async t => (await _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = "handle:" + familyHandle,
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Handle = productHandle,
                        Description = string.IsNullOrWhiteSpace(description) ? name.Trim() : description!,
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month
                    }
                }
            }, cancellationToken: t)).Product, c);
        _log.LogInformation("Plan {Handle} created for brand {Brand}", productHandle, row.Brand);
        return ToPlan(product, brands.ToDictionary(b => b.Id, b => b.Brand));
    }, ct, true);

    // ---------- staff: price in another currency ----------

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Run(async c =>
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter ISO code.");
        if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price)
            throw new BillingException(400, "price must be greater than zero with at most two decimal places.");
        var code = currency.Trim().ToUpperInvariant();

        Product product;
        try { product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: c)).Product; }
        catch (Exception ex) when (Status(ex, 404)) { throw new BillingException(404, "Plan not found."); }
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(422, "The plan has no default price point to price.");

        async Task<IReadOnlyList<CurrencyPrice>> Existing(CancellationToken t) =>
            (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = ProductId.Int(planId),
                PricePointId = PricePointIdCloneComponentPricePoint.Int(pricePointId),
                CurrencyPrices = true
            }, cancellationToken: t)).PricePoint.CurrencyPrices ?? new List<CurrencyPrice>();

        static CurrencyPrice? Find(IReadOnlyList<CurrencyPrice> l, string code) =>
            l.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase) && p.Role == CurrencyPriceRole.Baseline);
        bool Same(CurrencyPrice p) => p.Price is { } v && (decimal)v == price;

        var final = await _converge.Once($"ccy:{pricePointId}:{code}",
            async t => { var f = Find(await Existing(t), code); return f != null && Same(f) ? f : null; },
            async t =>
            {
                var current = Find(await Existing(t), code);
                if (current?.Id is { } existingId)
                {
                    await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existingId, Price = (double)price.Value } }
                        }
                    }, cancellationToken: t);
                }
                else
                {
                    // Create takes a whole number; a fractional price is then set exactly with an update.
                    await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = code, Price = (int)Math.Floor(price.Value), Role = CurrencyPriceRole.Baseline } }
                        }
                    }, cancellationToken: t);
                    var made = Find(await Existing(t), code);
                    if (made?.Id is { } madeId && !Same(made))
                        await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = madeId, Price = (double)price.Value } }
                            }
                        }, cancellationToken: t);
                }
                return Find(await Existing(t), code)!;
            }, c);
        if (!Same(final))
            throw new BillingException(422, $"The billing system holds {final.FormattedPrice ?? final.Price?.ToString(CultureInfo.InvariantCulture)} for {code}, not the requested price.");
        _log.LogInformation("Plan {Plan} priced {Price} {Currency}", planId, price, code);
        return new CurrencyPriceDto(planId, code, price.Value, final.FormattedPrice);
    }, ct, true);

    // ---------- staff: next billing date ----------

    public Task<BillingDateDto> SetNextBillingDate(int id, string? date, CancellationToken ct) => Run(async c =>
    {
        if (!TryDate(date, out var day)) throw new BillingException(400, "date must be a calendar date written YYYY-MM-DD.");
        var sub = await ReadSub(id, c);
        if (IsDead(sub)) throw new BillingException(409, $"A subscription that is {sub.State} is not billed again.");
        var offset = SiteOffset(sub);
        var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;
        if (day <= today) throw new BillingException(400, "The next billing date must be after today.");
        var target = new DateTimeOffset(day.AddHours(12), offset); // Maxio's own default time for a bare date

        bool OnDay(Subscription s) => s.CurrentPeriodEndsAt is { } e && e.ToOffset(offset).Date == day;
        var result = await _converge.Once($"nbd:{id}:{date}",
            async t => { var s = await ReadSub(id, t); return OnDay(s) ? s : null; },
            async t =>
            {
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: t);
                return await ReadSub(id, t);
            }, c);
        if (!OnDay(result)) throw new BillingException(422, "The billing system did not apply the new billing date.");
        _log.LogInformation("Subscription {Id} next billing set to {Date}", id, date);
        return new BillingDateDto(id, result.CurrentPeriodEndsAt, result.NextAssessmentAt);
    }, ct, true);
}
