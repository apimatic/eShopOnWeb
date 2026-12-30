using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Staff features: add a plan under a catalog brand, price a plan in another currency.</summary>
public sealed class AdminPlanService
{
    private readonly MaxioGateway _maxio;
    private readonly Turns _turns;
    private readonly IReadRepository<CatalogBrand> _brands;

    public AdminPlanService(MaxioGateway maxio, Turns turns, IReadRepository<CatalogBrand> brands)
    {
        _maxio = maxio;
        _turns = turns;
        _brands = brands;
    }

    private static string BrandHandle(CatalogBrand b) => $"eshop-brand-{b.Id}";

    // ---------- feature 8 ----------

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is not { } price || price <= 0 || decimal.Round(price, 2) != price)
            throw new BillingException(400, "monthlyPrice is required, must be greater than zero and have at most two decimals.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");

        var brands = await _brands.ListAsync(ct);
        var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null)
            throw new BillingException(422, $"'{request.Brand}' is not a brand in the catalog. Brands: {string.Join(", ", brands.Select(b => b.Brand))}.");

        var familyId = await EnsureFamilyAsync(brand, ct);
        var handle = Slug($"{BrandHandle(brand)}-{name}");
        var cents = (long)decimal.Round(price * 100m);

        Product? created = null;
        try
        {
            var r = await _maxio.Write("CreateProduct", (c, o, t) => c.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name,
                        Handle = handle,
                        Description = name,
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month
                    }
                }
            }, o, t));
            created = r.Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 422 && ex.Message.Contains("handle", StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(409, $"A plan with handle '{handle}' already exists.", false, ex);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var found = await FindByHandleAsync(handle, ct);
            if (found != null && found.PriceInCents == cents && found.Name == name) created = found;
            else throw;
        }
        var site = await _maxio.Read("ReadSite", (c, o, t) => c.Sites.ReadSite(o, t), ct);
        return PlanCatalog.ToDto(created!, site.Site.Currency);
    }

    private async Task<Product?> FindByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Read("ReadProductByHandle", (c, o, t) =>
                c.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, o, t), ct);
            return r.Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<int> FindFamilyAsync(string handle, CancellationToken ct)
    {
        var all = await _maxio.Read("ListProductFamilies", (c, o, t) =>
            c.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), o, t), ct);
        return all.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id ?? 0;
    }

    private Task<int> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = BrandHandle(brand);
        return _turns.Take("family|" + handle, async () =>
        {
            var id = await FindFamilyAsync(handle, ct);
            if (id != 0) return id;
            try
            {
                var r = await _maxio.Write("CreateProductFamily", (c, o, t) => c.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle }
                        }
                    }, o, t));
                return r.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned no product family.", true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
            {
                id = await FindFamilyAsync(handle, ct);
                if (id != 0) return id;
                throw;
            }
        }, ct);
    }

    private static string Slug(string s) =>
        Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    // ---------- feature 9 ----------

    public Task<CurrencyPriceResponse> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct) =>
        _turns.Take("plan|" + planId, async () =>
        {
            var currency = request.Currency?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(currency)) throw new BillingException(400, "currency is required.");
            if (request.Price is not { } price || price <= 0 || decimal.Round(price, 2) != price)
                throw new BillingException(400, "price is required, must be greater than zero and have at most two decimals.");

            var site = await _maxio.Read("ReadSite", (c, o, t) => c.Sites.ReadSite(o, t), ct);
            var allowed = site.Site.NonPrimaryCurrencies ?? new List<string>();
            var enabled = allowed.Count == 0
                ? "No currency besides the site currency is enabled on the billing site."
                : $"Enabled: {string.Join(", ", allowed)}.";
            if (string.Equals(site.Site.Currency, currency, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(422, $"{currency} is the site's own currency, so it needs no currency price. {enabled}");
            if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
                throw new BillingException(422, $"{currency} is not enabled on the billing site. {enabled}");

            var product = (await _maxio.Read("ReadProduct", (c, o, t) =>
                c.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, o, t), ct)).Product;
            if (product.ArchivedAt != null) throw new BillingException(404, "Plan not found.");
            var pricePointId = product.DefaultProductPricePointId
                ?? throw new BillingException(422, "The plan has no default price point.");

            var pp = await ReadPricePointAsync(planId, pricePointId, ct);
            if (pp.UseSiteExchangeRate != false)
            {
                // Currency prices only apply to a fixed-price price point: make a fixed copy the default.
                var handle = Slug((product.Handle ?? $"plan-{planId}") + "-fixed");
                var created = await _maxio.Write("CreateProductPricePoint", (c, o, t) => c.ProductPricePoints.CreateProductPricePoint(
                    new CreateProductPricePointOperationRequest
                    {
                        ProductId = planId,
                        Body = new CreateProductPricePointRequest
                        {
                            PricePoint = new CreateProductPricePoint
                            {
                                Name = "Fixed price",
                                Handle = handle,
                                PriceInCents = product.PriceInCents ?? 0,
                                Interval = product.Interval ?? 1,
                                IntervalUnit = product.IntervalUnit ?? IntervalUnit.Month,
                                UseSiteExchangeRate = false
                            }
                        }
                    }, o, t));
                pricePointId = created.PricePoint.Id ?? throw new BillingException(502, "Maxio returned no price point.", true);
                int newId = pricePointId;
                await _maxio.Write("PromoteProductPricePointToDefault", (c, o, t) => c.ProductPricePoints.PromoteProductPricePointToDefault(
                    new PromoteProductPricePointToDefaultRequest { ProductId = planId, PricePointId = newId }, o, t));
                pp = await ReadPricePointAsync(planId, pricePointId, ct);
            }

            int ppId = pricePointId;
            var existing = pp.CurrencyPrices?.FirstOrDefault(cp => string.Equals(cp.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (existing?.Price is { } cur && (decimal)cur == price)
                return new CurrencyPriceResponse { PlanId = planId, Currency = currency, Price = price };

            if (existing == null)
            {
                var whole = (int)Math.Round(price, MidpointRounding.AwayFromZero);
                var made = await _maxio.Write("CreateProductCurrencyPrices", (c, o, t) => c.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<CreateProductCurrencyPrice>
                            {
                                new() { Currency = currency, Price = whole, Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, o, t));
                existing = made.CurrencyPrices.FirstOrDefault(cp => string.Equals(cp.Currency, currency, StringComparison.OrdinalIgnoreCase));
                if (existing?.Price is { } c2 && (decimal)c2 == price)
                    return new CurrencyPriceResponse { PlanId = planId, Currency = currency, Price = price };
            }

            var priceId = existing?.Id ?? throw new BillingException(502, "Maxio returned no currency price id.", true);
            await _maxio.Write("UpdateProductCurrencyPrices", (c, o, t) => c.ProductPricePoints.UpdateProductCurrencyPrices(
                new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = ppId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = priceId, Price = (double)price } }
                    }
                }, o, t));

            var verify = await ReadPricePointAsync(planId, ppId, ct);
            var now = verify.CurrencyPrices?.FirstOrDefault(cp => string.Equals(cp.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (now?.Price is not { } got || (decimal)got != price)
                throw new BillingException(502, $"The billing system holds {now?.Price} {currency} for the plan instead of {price}.");
            return new CurrencyPriceResponse { PlanId = planId, Currency = currency, Price = price };
        }, ct);

    private async Task<ProductPricePoint> ReadPricePointAsync(int planId, int pricePointId, CancellationToken ct)
        => (await _maxio.Read("ReadProductPricePoint", (c, o, t) => c.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, o, t), ct)).PricePoint;
}
