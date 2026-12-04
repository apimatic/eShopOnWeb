using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

/// <summary>Staff operations on plans.</summary>
public class PlanAdminService
{
    private readonly MaxioGateway _maxio;
    private readonly PlanCatalog _plans;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;

    public PlanAdminService(MaxioGateway maxio, PlanCatalog plans, ClaimStore claims, IReadRepository<CatalogBrand> brands)
    {
        _maxio = maxio;
        _plans = plans;
        _claims = claims;
        _brands = brands;
    }

    // ---- new plan --------------------------------------------------------------------------------

    public async Task<PlanDto> CreatePlanAsync(string name, decimal price, string brand, CancellationToken ct)
    {
        var catalogBrand = await FindBrandAsync(brand, ct);
        var cents = price * 100m;
        if (cents != decimal.Truncate(cents))
            throw BillingException.BadRequest("price may have at most two decimal places.");

        var familyId = await EnsureFamilyAsync(catalogBrand, ct);
        var handle = $"eshop-{catalogBrand.Id}-{Slug(name)}";

        var claimKey = $"plan:{catalogBrand.Id}:{Slug(name)}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw BillingException.Conflict($"A plan named '{name}' is already being created for brand '{catalogBrand.Brand}'.");
        try
        {
            var created = await _maxio.WriteAsync<ProductResponse, MaxioAdvancedBilling.Errors.CreateProductError>(
                "CreateProduct",
                t => _maxio.Sdk.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = name,
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.Json(b) : null,
                t => _maxio.Sdk.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t)!,
                ct);

            var p = created.Product;
            return new PlanDto(p.Id ?? 0, p.Handle ?? handle, p.Name ?? name, (p.PriceInCents ?? (long)cents) / 100m,
                p.PriceInCents ?? (long)cents, catalogBrand.Id, catalogBrand.Brand);
        }
        catch (BillingException ex) when (ex.StatusCode == 422 && ex.Message.Contains("handle", StringComparison.OrdinalIgnoreCase))
        {
            throw BillingException.Conflict($"A plan named '{name}' already exists for brand '{catalogBrand.Brand}'.");
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    private async Task<CatalogBrand> FindBrandAsync(string brand, CancellationToken ct)
    {
        var all = await _brands.ListAsync(ct);
        var match = int.TryParse(brand, out var id) ? all.FirstOrDefault(b => b.Id == id) : null;
        match ??= all.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        return match ?? throw BillingException.Unprocessable(
            $"'{brand}' is not a brand in the shop's catalog. Known brands: {string.Join(", ", all.Select(b => b.Brand))}.");
    }

    private async Task<int> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = PlanCatalog.FamilyHandle(brand.Id);
        var id = await FindFamilyAsync(handle, ct);
        if (id != null) return id.Value;

        var claimKey = $"family:{brand.Id}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            return await FindFamilyAsync(handle, ct)
                ?? throw BillingException.Conflict("The brand's product family is being created; try again shortly.");
        }

        try
        {
            var created = await _maxio.WriteAsync<ProductFamilyResponse, MaxioAdvancedBilling.Errors.CreateProductFamilyError>(
                "CreateProductFamily",
                t => _maxio.Sdk.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle }
                    }
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.Json(b) : null,
                async t =>
                {
                    var found = await FindFamilyAsync(handle, t);
                    return found == null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = found, Handle = handle } };
                }, ct);
            return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing system did not return the product family.");
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    private async Task<int?> FindFamilyAsync(string handle, CancellationToken ct)
    {
        var families = await _maxio.RunAsync("ListProductFamilies",
            t => _maxio.Sdk.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
        return families.FirstOrDefault(f => f.ProductFamily?.Handle == handle && f.ProductFamily.ArchivedAt == null)?.ProductFamily?.Id;
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) && ch < 128 ? ch : '-');
        var slug = string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "plan" : slug;
    }

    // ---- price in another currency ---------------------------------------------------------------

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string currency, decimal price, CancellationToken ct)
    {
        var plan = await _plans.RequireByIdAsync(planId, ct);

        var product = await _maxio.RunAsync("ReadProduct",
            t => _maxio.Sdk.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t), ct);
        var pricePointId = product.Product.DefaultProductPricePointId
            ?? throw new BillingException(502, "The billing system did not return the plan's default price point.");

        var site = await _maxio.RunAsync("ReadSite", t => _maxio.Sdk.Sites.ReadSite(cancellationToken: t), ct);
        if (string.Equals(site.Site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw BillingException.Unprocessable($"{currency} is the site's own currency; the plan's price is already in it.");

        var claimKey = $"currency:{planId}:{currency}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw BillingException.Conflict($"Another request is already pricing plan {planId} in {currency}.");
        try
        {
            var existing = await ReadCurrencyPricesAsync(planId, pricePointId, ct);
            var current = existing.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

            if (current?.Id != null)
            {
                await _maxio.WriteAsync<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError>(
                    "UpdateProductCurrencyPrices",
                    t => _maxio.Sdk.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = current.Id.Value, Price = (double)price }]
                        }
                    }, cancellationToken: t),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? MaxioGateway.Json(b) : null,
                    t => SettleCurrencyAsync(planId, pricePointId, currency, price, t), ct);
            }
            else
            {
                await _maxio.WriteAsync<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(
                    "CreateProductCurrencyPrices",
                    t => _maxio.Sdk.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice
                            {
                                Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline
                            }]
                        }
                    }, cancellationToken: t),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? MaxioGateway.Json(b) : null,
                    t => SettleCurrencyAsync(planId, pricePointId, currency, (int)price, t), ct);
            }

            // read back: the create call takes whole units, the update takes a decimal
            var after = (await ReadCurrencyPricesAsync(planId, pricePointId, ct))
                .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (after?.Price != null && (decimal)after.Price.Value != price && current?.Id == null && after.Id != null)
            {
                await _maxio.WriteAsync<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError>(
                    "UpdateProductCurrencyPrices",
                    t => _maxio.Sdk.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = after.Id.Value, Price = (double)price }]
                        }
                    }, cancellationToken: t),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? MaxioGateway.Json(b) : null,
                    t => SettleCurrencyAsync(planId, pricePointId, currency, price, t), ct);
                after = (await ReadCurrencyPricesAsync(planId, pricePointId, ct))
                    .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            }

            if (after?.Price == null || (decimal)after.Price.Value != price)
                throw new BillingException(502, $"The billing system accepted the price but reads {after?.Price} for {currency} instead of {price}.");
            return new CurrencyPriceDto(plan.Id, currency, (decimal)after.Price.Value);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    private async Task<IReadOnlyList<CurrencyPrice>> ReadCurrencyPricesAsync(int planId, int pricePointId, CancellationToken ct)
    {
        var pp = await _maxio.RunAsync("ReadProductPricePoint", t => _maxio.Sdk.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true,
            }, cancellationToken: t), ct);
        return pp.PricePoint.CurrencyPrices ?? [];
    }

    private async Task<CurrencyPricesResponse?> SettleCurrencyAsync(int planId, int pricePointId, string currency, decimal price, CancellationToken ct)
    {
        var rows = await ReadCurrencyPricesAsync(planId, pricePointId, ct);
        var hit = rows.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        return hit?.Price != null && (decimal)hit.Price.Value == price ? new CurrencyPricesResponse { CurrencyPrices = rows } : null;
    }
}
