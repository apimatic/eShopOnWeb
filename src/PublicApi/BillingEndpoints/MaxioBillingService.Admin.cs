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
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

// Staff features: new plans and currency prices.
public sealed partial class MaxioBillingService
{
    // ------------------------------------------------------------------ 8. new plan

    public async Task<IResult> CreatePlan(CreatePlanRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.MonthlyPrice is not { } price || price <= 0 || decimal.Round(price, 2) != price)
            throw new BillingException(400, "monthlyPrice must be greater than zero with at most two decimals.");

        // the plan's brand must be one of the shop's catalog brands
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        var byName = brands.FirstOrDefault(b => string.Equals(b.Brand, req.Brand?.Trim(), StringComparison.OrdinalIgnoreCase));
        var byId = req.BrandId is int bid ? brands.FirstOrDefault(b => b.Id == bid) : null;
        var brand = req.BrandId != null ? byId : byName;
        if (brand == null || (req.BrandId != null && !string.IsNullOrWhiteSpace(req.Brand) && byName?.Id != brand.Id))
            throw new BillingException(422, "Unknown brand: the brand must be one of the shop's catalog brands.");

        var handle = Slug(req.Name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        var key = await Claim($"plan:{handle}");
        try
        {
            if (await Read(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)) != null)
                throw new BillingException(409, "A plan with that name already exists.");

            // a brand is a Maxio product family whose handle is brand-{CatalogBrand.Id}
            var familyHandle = BRAND_PREFIX + brand.Id;
            var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
            var family = families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle);
            if (family == null)
            {
                var famKey = await Claim($"family:{brand.Id}");
                try
                {
                    var fam = await Settle(
                        () => Typed<ProductFamilyResponse, CreateProductFamilyError>(
                            () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                            {
                                Body = new CreateProductFamilyRequest
                                {
                                    ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle }
                                }
                            }, cancellationToken: ct),
                            e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
                        async () => (await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct))
                            .FirstOrDefault(x => x.ProductFamily?.Handle == familyHandle),
                        "create brand family");
                    family = fam.ProductFamily;
                }
                finally
                {
                    await Release(famKey);
                }
            }
            var familyId = family?.Id ?? throw new BillingException(502, "Billing system did not return the brand family.");

            var created = await Settle(
                () => Typed<ProductResponse, CreateProductError>(
                    () => _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = req.Name.Trim(),
                                Description = string.IsNullOrWhiteSpace(req.Description) ? req.Name.Trim() : req.Description,
                                PriceInCents = (long)(price * 100),
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                Handle = handle
                            }
                        }
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
                () => Read(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)),
                "create plan");
            return Results.Json(ToDto(created.Product), statusCode: 201);
        }
        finally
        {
            await Release(key);
        }
    }

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray();
        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    // ------------------------------------------------------------------ 9. currency price

    public async Task<IResult> AddCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        var currency = req.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency)) throw new BillingException(400, "currency is required.");
        if (req.Price is not { } price || price <= 0) throw new BillingException(400, "price must be greater than zero.");

        var product = (await Read(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct)))?.Product
            ?? throw new BillingException(404, "Plan not found.");
        if (product.ArchivedAt != null) throw new BillingException(409, "The plan is archived.");

        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        var allowed = site.NonPrimaryCurrencies ?? [];
        if (allowed.Count > 0 && !allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"Currency '{currency}' is not enabled on the site. Allowed: {string.Join(", ", allowed)}.");

        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");

        var key = await Claim($"currency:{planId}:{currency}");
        try
        {
            Task<ProductPricePointResponse> ReadPoint() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true
            }, cancellationToken: ct);

            var existing = (await ReadPoint()).PricePoint.CurrencyPrices?
                .FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));

            if (existing?.Id is int existingId)
            {
                var upd = await UpdatePrice(pricePointId, existingId, price, ct);
                return Results.Ok(ToCurrencyDto(planId, upd.CurrencyPrices, currency));
            }

            var created = await Settle(
                () => Typed<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice
                            {
                                Currency = currency,
                                Price = (int)Math.Floor(price),
                                Role = CurrencyPriceRole.Baseline
                            }]
                        }
                    }, cancellationToken: ct),
                    e => ErrorMap(e.TryGetErrorArrayMapResponse1(out var b) ? b : null)),
                async () =>
                {
                    var p = (await ReadPoint()).PricePoint.CurrencyPrices?
                        .FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase));
                    return p == null ? null : new CurrencyPricesResponse { CurrencyPrices = [p] };
                },
                "create currency price");

            var made = created.CurrencyPrices.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
            // The SDK only creates whole-unit prices; a fractional price is set exactly by a follow-up update.
            if (price != Math.Floor(price) && made?.Id is int madeId)
                created = await UpdatePrice(pricePointId, madeId, price, ct);
            return Results.Json(ToCurrencyDto(planId, created.CurrencyPrices, currency), statusCode: 201);
        }
        finally
        {
            await Release(key);
        }
    }

    private Task<CurrencyPricesResponse> UpdatePrice(int pricePointId, int currencyPriceId, decimal price, CancellationToken ct) =>
        Typed<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
            () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price }] }
            }, cancellationToken: ct),
            e => ErrorMap(e.TryGetErrorArrayMapResponse1(out var b) ? b : null));

    private static IEnumerable<string>? ErrorMap(ErrorArrayMapResponse1? b) =>
        b?.Errors?.Select(kv => $"{kv.Key}: {kv.Value}");

    private static CurrencyPriceDto ToCurrencyDto(int planId, IReadOnlyList<CurrencyPrice>? prices, string currency)
    {
        var p = prices?.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase));
        return new CurrencyPriceDto(planId, currency, (decimal?)p?.Price, p?.FormattedPrice);
    }
}
