using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, long PriceInCents,
    int? Interval, string? IntervalUnit, string? Brand);

public record OfferedPlans(List<PlanDto> Plans, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, double Price, string? FormattedPrice);

/// <summary>Plans = Maxio products; a plan's brand = the name of the product family it sits in.</summary>
public class PlanService
{
    private const int PerPage = 200;
    private const int MaxPages = 25;

    private readonly MaxioGateway _maxio;
    private readonly MaxioClaims _claims;
    private readonly IReadRepository<CatalogBrand> _brands;

    public PlanService(MaxioGateway maxio, MaxioClaims claims, IReadRepository<CatalogBrand> brands)
    {
        _maxio = maxio;
        _claims = claims;
        _brands = brands;
    }

    /// <summary>The plans a shopper may subscribe to: the site's non-archived products.</summary>
    public async Task<OfferedPlans> ListOffered(CancellationToken ct)
    {
        return await _maxio.Run(async token =>
        {
            var plans = new List<PlanDto>();
            var truncated = false;
            for (var page = 1; ; page++)
            {
                var batch = await _maxio.Client.Products.ListProducts(
                    new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: token);
                plans.AddRange(batch.Select(p => p.Product).Where(p => p != null && p.ArchivedAt == null && p.Id != null
                    && !string.IsNullOrEmpty(p.Handle)).Select(ToDto!));
                if (batch.Count < PerPage)
                    break;
                if (page >= MaxPages)
                {
                    truncated = true; // the guard stopped the loop while the last page was still full
                    break;
                }
            }
            return new OfferedPlans(plans, truncated);
        }, ct);
    }

    public async Task<PlanDto> RequireOfferedHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw BillingException.BadRequest("planHandle is required.");
        var plans = (await ListOffered(ct)).Plans;
        return plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal))
            ?? throw BillingException.BadRequest($"'{handle}' is not a plan that can be subscribed to.");
    }

    public async Task<PlanDto> RequireOfferedId(int planId, CancellationToken ct)
    {
        var plans = (await ListOffered(ct)).Plans;
        return plans.FirstOrDefault(p => p.Id == planId)
            ?? throw BillingException.NotFound($"Plan {planId} does not exist.");
    }

    public async Task<PlanDto> Create(string? name, decimal? monthlyPrice, string? brand, string? description, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw BillingException.BadRequest("name is required.");
        if (monthlyPrice is null || monthlyPrice < 0)
            throw BillingException.BadRequest("monthlyPrice is required and cannot be negative.");
        if (string.IsNullOrWhiteSpace(brand))
            throw BillingException.BadRequest("brand is required.");
        var cents = decimal.Round(monthlyPrice.Value * 100m, 0, MidpointRounding.AwayFromZero);
        if (cents != monthlyPrice.Value * 100m)
            throw BillingException.BadRequest("monthlyPrice cannot have more than two decimals.");

        // The brand must be one of the shop's catalog brands; its exact catalog spelling names the family.
        var catalogBrand = (await _brands.ListAsync(ct))
            .FirstOrDefault(b => string.Equals(b.Brand.Trim(), brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand == null)
            throw BillingException.BadRequest($"'{brand}' is not a brand in the catalog.");
        var brandName = catalogBrand.Brand;
        var planName = name.Trim();

        return await _maxio.Run(async token =>
        {
            var familyId = await FindOrCreateFamily(brandName, token);

            await using var claim = await _claims.Take($"plan:{brandName.ToLowerInvariant()}:{planName.ToLowerInvariant()}");
            var existing = await FindProduct(familyId, planName, token);
            if (existing != null)
                throw BillingException.Conflict($"Brand '{brandName}' already has a plan named '{planName}'.");

            var created = await _maxio.Call<ProductResponse, CreateProductError>(
                t => _maxio.Client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = planName,
                            Handle = Slug(brandName) + "-" + Slug(planName),
                            Description = string.IsNullOrWhiteSpace(description) ? planName : description.Trim(),
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: t),
                e => e.Match(onErrorListResponse1: MaxioGateway.Describe, otherwise: MaxioGateway.Raw),
                token,
                reconcile: async t => (await FindProduct(familyId, planName, t)) is { } p ? new ProductResponse { Product = p } : null);
            return ToDto(created.Product);
        }, ct);
    }

    private async Task<Product?> FindProduct(int familyId, string name, CancellationToken ct)
    {
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _maxio.Client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct);
            var hit = batch.Select(p => p.Product).FirstOrDefault(p => p.ArchivedAt == null
                && p.ProductFamily?.Id == familyId && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (hit != null)
                return hit;
            if (batch.Count < PerPage)
                break;
        }
        return null;
    }

    private async Task<int> FindOrCreateFamily(string brandName, CancellationToken ct)
    {
        async Task<int?> Find(CancellationToken t)
        {
            var families = await _maxio.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.ArchivedAt == null
                && string.Equals(f.Name, brandName, StringComparison.Ordinal))?.Id;
        }

        var found = await Find(ct);
        if (found != null)
            return found.Value;

        var claim = await _claims.TryTake($"family:{brandName.ToLowerInvariant()}");
        if (claim == null)
        {
            // another request is creating this family: wait for it to appear
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(500, ct);
                found = await Find(ct);
                if (found != null)
                    return found.Value;
            }
            throw BillingException.Conflict("The brand is being set up by another request. Try again in a moment.");
        }

        await using (claim)
        {
            found = await Find(ct);
            if (found != null)
                return found.Value;
            var slug = Slug(brandName);
            var created = await _maxio.Call<ProductFamilyResponse, CreateProductFamilyError>(
                t => _maxio.Client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brandName, Handle = $"brand-{slug}" }
                    }
                }, cancellationToken: t),
                e => e.Match(onErrorListResponse1: MaxioGateway.Describe, otherwise: MaxioGateway.Raw),
                ct,
                reconcile: async t => (await Find(t)) is { } id ? new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id, Name = brandName } } : null);
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Billing system returned no family.");
        }
    }

    /// <summary>Prices a plan in another currency (the site must have that currency enabled).</summary>
    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency))
            throw BillingException.BadRequest("currency is required.");
        if (price is null || price <= 0)
            throw BillingException.BadRequest("price is required and must be positive.");
        var code = currency.Trim().ToUpperInvariant();

        return await _maxio.Run(async token =>
        {
            var plan = await RequireOfferedId(planId, token);

            var site = (await _maxio.Call<SiteResponse>(t => _maxio.Client.Sites.ReadSite(cancellationToken: t), token)).Site;
            if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
                throw BillingException.BadRequest($"{code} is the site's own currency; the plan's main price is in it.");
            if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
                throw BillingException.BadRequest($"{code} is not a currency enabled on the billing site.");

            var product = (await _maxio.Call<ProductResponse>(t => _maxio.Client.Products.ReadProduct(
                new ReadProductRequest { ProductId = plan.Id }, cancellationToken: t), token)).Product;
            var pricePointId = product.DefaultProductPricePointId
                ?? throw new BillingException(502, "The plan has no default price point.");

            await using var claim = await _claims.Take($"currency:{planId}:{code}");

            async Task<IReadOnlyList<CurrencyPrice>> Read(CancellationToken t) =>
                (await _maxio.Client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = plan.Id,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: t)).PricePoint.CurrencyPrices ?? new List<CurrencyPrice>();

            var current = (await Read(token)).FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            var amount = (double)price.Value;

            if (current?.Id != null)
            {
                await _maxio.Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                    t => _maxio.Client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = current.Id.Value, Price = amount }]
                        }
                    }, cancellationToken: t),
                    e => e.Match(onErrorArrayMapResponse1: MaxioGateway.Describe, otherwise: MaxioGateway.Raw),
                    token);
            }
            else
            {
                await _maxio.Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    t => _maxio.Client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice
                            {
                                Currency = code,
                                Price = (int)decimal.Round(price.Value, 0, MidpointRounding.AwayFromZero),
                                Role = CurrencyPriceRole.Baseline,
                            }]
                        }
                    }, cancellationToken: t),
                    e => e.Match(onErrorArrayMapResponse1: MaxioGateway.Describe, otherwise: MaxioGateway.Raw),
                    token,
                    reconcile: async t => (await Read(t)).Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))
                        ? new CurrencyPricesResponse { CurrencyPrices = await Read(t) } : null);

                if (price.Value != decimal.Round(price.Value, 0))
                {
                    // create only takes a whole number: set the exact amount on the price just created
                    var created = (await Read(token)).First(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                    await _maxio.Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                        t => _maxio.Client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = created.Id!.Value, Price = amount }]
                            }
                        }, cancellationToken: t),
                        e => e.Match(onErrorArrayMapResponse1: MaxioGateway.Describe, otherwise: MaxioGateway.Raw),
                        token);
                }
            }

            var stored = (await Read(token)).FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))
                ?? throw new BillingException(502, "The currency price was not found after it was saved.");
            return new CurrencyPriceDto(planId, code, stored.Price ?? amount, stored.FormattedPrice);
        }, ct);
    }

    private static string Slug(string text) => Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private static PlanDto ToDto(Product p) => new(
        p.Id ?? 0, p.Handle ?? string.Empty, p.Name ?? string.Empty, p.Description, p.PriceInCents ?? 0,
        p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);
}
