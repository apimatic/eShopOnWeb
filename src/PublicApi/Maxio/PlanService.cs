using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int? BrandId, string? Brand);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

/// <summary>Plans are Maxio products; each catalog brand has its own product family.</summary>
public class PlanService
{
    public const string FamilyPrefix = "eshop-brand-";
    private const int PerPage = 200;
    private const int MaxProductPages = 50;

    private readonly MaxioGateway _gw;
    private readonly IReadRepository<CatalogBrand> _brands;

    public PlanService(MaxioGateway gateway, IReadRepository<CatalogBrand> brands)
    {
        _gw = gateway;
        _brands = brands;
    }

    /// <summary>F1: the plans a shopper can subscribe to (non-archived products).</summary>
    public Task<IReadOnlyList<PlanDto>> ListAsync(CancellationToken ct) =>
        _gw.Bounded(MaxioGateway.ShortBudget, ct, token => ListOfferedAsync(token));

    public async Task<IReadOnlyList<PlanDto>> ListOfferedAsync(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var plans = new List<PlanDto>();
        for (var page = 1; ; page++)
        {
            if (page > MaxProductPages)
                throw new MaxioBillingException(502, "The plan list is too large to return.");
            var p = page;
            var batch = await _gw.Read((o, t) => _gw.Client.Products.ListProducts(
                new ListProductsRequest { Page = p, PerPage = PerPage }, requestOptions: o, cancellationToken: t), ct);
            foreach (var item in batch)
            {
                var product = item.Product;
                if (product?.Id is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null) continue;
                plans.Add(ToDto(product, brands));
            }
            if (batch.Count < PerPage) break;
        }
        return plans;
    }

    /// <summary>The handle a caller supplies must be one that the plans list offers.</summary>
    public async Task<PlanDto> RequireOfferedHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new MaxioBillingException(422, "A plan handle is required.");
        var plans = await ListOfferedAsync(ct);
        return plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new MaxioBillingException(422, "That plan handle is not offered.");
    }

    public async Task<PlanDto> RequireOfferedIdAsync(int planId, CancellationToken ct)
    {
        var plans = await ListOfferedAsync(ct);
        return plans.FirstOrDefault(p => p.Id == planId)
            ?? throw new MaxioBillingException(404, "No such plan.");
    }

    /// <summary>F8: staff add a plan with a name, a monthly price and a catalog brand.</summary>
    public Task<PlanDto> CreateAsync(string? name, decimal? monthlyPrice, int? brandId, string? brandName, CancellationToken ct) =>
        _gw.Bounded(MaxioGateway.ShortBudget, ct, async token =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new MaxioBillingException(422, "A plan name is required.");
            if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
                throw new MaxioBillingException(422, "The monthly price must be greater than zero, with at most two decimals.");

            var brands = await _brands.ListAsync(token);
            CatalogBrand? brand = brandId is not null
                ? brands.FirstOrDefault(b => b.Id == brandId)
                : !string.IsNullOrWhiteSpace(brandName)
                    ? brands.FirstOrDefault(b => string.Equals(b.Brand, brandName.Trim(), StringComparison.OrdinalIgnoreCase))
                    : null;
            if (brand is null) throw new MaxioBillingException(422, "The brand must be one of the shop's catalog brands.");

            var familyHandle = FamilyPrefix + brand.Id;
            var familyId = await EnsureFamilyAsync(brand, familyHandle, token);
            var handle = Slug($"{brand.Id}-{name}");
            var cents = (long)(monthlyPrice.Value * 100m);

            var created = await _gw.Claimed($"plan:{handle}", token, () => _gw.WriteSettled<ProductResponse, CreateProductError>(
                (o, t) => _gw.Client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = $"{name.Trim()} ({brand.Brand})",
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                            RequireCreditCard = false,
                        },
                    },
                }, requestOptions: o, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Reasons(l.Errors) : null,
                async t => await FindProductByHandleAsync(handle, t),
                token));

            return ToDto(created.Product, brands);
        });

    private async Task<ProductResponse?> FindProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return await _gw.Read((o, t) => _gw.Client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle }, requestOptions: o, cancellationToken: t), ct);
        }
        catch (MaxioBillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<int> EnsureFamilyAsync(CatalogBrand brand, string handle, CancellationToken ct)
    {
        async Task<int?> Find(CancellationToken t)
        {
            var all = await _gw.Read((o, tk) => _gw.Client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), requestOptions: o, cancellationToken: tk), t);
            return all.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f is not null && f.ArchivedAt is null && string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var existing = await Find(ct);
        if (existing is not null) return existing.Value;

        var created = await _gw.Claimed($"family:{brand.Id}", ct, async () =>
        {
            // another caller may have created it while we waited for the claim
            var again = await Find(ct);
            if (again is not null) return again.Value;
            var response = await _gw.WriteSettled<ProductFamilyResponse, CreateProductFamilyError>(
                (o, t) => _gw.Client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle },
                    },
                }, requestOptions: o, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Reasons(l.Errors) : null,
                async t =>
                {
                    var id = await Find(t);
                    return id is null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id, Handle = handle } };
                },
                ct);
            return response.ProductFamily?.Id ?? throw new MaxioBillingException(502, "The billing service did not return the product family.");
        });
        return created;
    }

    /// <summary>F9: price a plan in another currency.</summary>
    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) =>
        _gw.Bounded(MaxioGateway.ShortBudget, ct, async token =>
        {
            if (string.IsNullOrWhiteSpace(currency)) throw new MaxioBillingException(422, "A currency is required.");
            if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price)
                throw new MaxioBillingException(422, "The price must be greater than zero, with at most two decimals.");
            var code = currency.Trim().ToUpperInvariant();

            await RequireOfferedIdAsync(planId, token);

            var site = await _gw.Read((o, t) => _gw.Client.Sites.ReadSite(requestOptions: o, cancellationToken: t), token);
            var allowed = site.Site?.NonPrimaryCurrencies ?? Array.Empty<string>();
            if (!allowed.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
                throw new MaxioBillingException(422, $"The currency must be one of the site's additional currencies: {string.Join(", ", allowed)}.");

            var product = await _gw.Read((o, t) => _gw.Client.Products.ReadProduct(
                new ReadProductRequest { ProductId = planId }, requestOptions: o, cancellationToken: t), token);
            var pricePointId = product.Product.DefaultProductPricePointId
                ?? throw new MaxioBillingException(422, "The plan has no default price point to price in another currency.");

            return await _gw.Claimed($"currency:{planId}:{code}", token, async () =>
            {
                async Task<ProductPricePointResponse> ReadPoint(CancellationToken t) =>
                    await _gw.Read((o, tk) => _gw.Client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                    {
                        ProductId = planId,
                        PricePointId = pricePointId,
                        CurrencyPrices = true,
                    }, requestOptions: o, cancellationToken: tk), t);

                CurrencyPrice? Row(ProductPricePointResponse r) => r.PricePoint.CurrencyPrices?
                    .FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));

                var point = await ReadPoint(token);
                var existing = Row(point);
                var target = (double)price.Value;

                if (existing?.Id is null)
                {
                    var made = await _gw.WriteSettled<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                        (o, t) => _gw.Client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<CreateProductCurrencyPrice>
                                {
                                    new() { Currency = code, Price = (int)Math.Round(price.Value, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline },
                                },
                            },
                        }, requestOptions: o, cancellationToken: t),
                        e => e.TryGetErrorArrayMapResponse1(out var m) ? MaxioGateway.Reasons(m.Errors?.Select(kv => $"{kv.Key}: {kv.Value}")) : null,
                        async t =>
                        {
                            var r = await ReadPoint(t);
                            var row = Row(r);
                            return row is null ? null : new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice> { row } };
                        },
                        token);
                    var newId = made.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))?.Id;
                    if (newId is null) throw new MaxioBillingException(502, "The billing service did not return the new currency price.");
                    existing = made.CurrencyPrices.First(c => c.Id == newId);
                    if (existing.Price == target) return new CurrencyPriceDto(planId, code, price.Value);
                    return await UpdateAsync(newId.Value);
                }

                if (existing.Price == target) return new CurrencyPriceDto(planId, code, price.Value);
                return await UpdateAsync(existing.Id.Value);

                async Task<CurrencyPriceDto> UpdateAsync(int rowId)
                {
                    await _gw.WriteSettled<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                        (o, t) => _gw.Client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = rowId, Price = target } },
                            },
                        }, requestOptions: o, cancellationToken: t),
                        e => e.TryGetErrorArrayMapResponse1(out var m) ? MaxioGateway.Reasons(m.Errors?.Select(kv => $"{kv.Key}: {kv.Value}")) : null,
                        async t =>
                        {
                            var row = Row(await ReadPoint(t));
                            return row?.Price == target ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice> { row } } : null;
                        },
                        token);
                    return new CurrencyPriceDto(planId, code, price.Value);
                }
            });
        });

    private static PlanDto ToDto(Product product, IReadOnlyList<CatalogBrand> brands)
    {
        int? brandId = null;
        string? brandName = null;
        var familyHandle = product.ProductFamily?.Handle;
        if (familyHandle is not null && familyHandle.StartsWith(FamilyPrefix, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(familyHandle[FamilyPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            var brand = brands.FirstOrDefault(b => b.Id == id);
            if (brand is not null) { brandId = brand.Id; brandName = brand.Brand; }
        }
        return new PlanDto(product.Id ?? 0, product.Handle ?? string.Empty, product.Name ?? string.Empty,
            (product.PriceInCents ?? 0) / 100m, brandId, brandName);
    }

    private static string Slug(string value)
    {
        var sb = new StringBuilder();
        foreach (var ch in value.ToLowerInvariant())
            sb.Append(ch is >= 'a' and <= 'z' or >= '0' and <= '9' ? ch : '-');
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }
}
