using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Billing.Services;

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, int PricePointId);

public class AdminBillingService
{
    private readonly MaxioGateway _maxio;
    private readonly ClaimStore _claims;
    private readonly PlanCatalog _plans;
    private readonly IReadRepository<CatalogBrand> _brands;

    public AdminBillingService(MaxioGateway maxio, ClaimStore claims, PlanCatalog plans, IReadRepository<CatalogBrand> brands)
    {
        _maxio = maxio;
        _claims = claims;
        _plans = plans;
        _brands = brands;
    }

    // ---- new plan ----

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, int brandId, CancellationToken requestAborted)
    {
        _maxio.Begin(requestAborted);
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice || monthlyPrice > 10_000_000m)
            throw new BillingException(400, "monthlyPrice must be a positive amount with at most two decimals.");
        var brand = await _brands.GetByIdAsync(brandId);
        if (brand == null) throw new BillingException(422, $"Brand {brandId} is not a brand in the shop's catalog.");

        var handle = PlanCatalog.Slug($"{brand.Brand}-{name}");
        await using var planClaim = await _claims.ClaimAsync($"plan:{brand.Id}:{handle}", requestAborted);

        var existing = (await _plans.ListPlansAsync()).Plans.FirstOrDefault(p => p.Handle == handle);
        if (existing != null) throw new BillingException(409, $"A plan named '{name}' already exists for brand '{brand.Brand}'.");

        var families = (await _plans.ListFamiliesAsync()).Where(f => PlanCatalog.FamilyMatchesBrand(f, brand.Brand)).OrderBy(f => f.Id).ToList();
        ProductFamily family;
        if (families.Count > 0) family = families[0];
        else
        {
            await using var famClaim = await _claims.ClaimAsync($"family:{brand.Id}", requestAborted);
            var again = (await _plans.ListFamiliesAsync()).FirstOrDefault(f => PlanCatalog.FamilyMatchesBrand(f, brand.Brand));
            if (again != null) family = again;
            else
            {
                var created = await _maxio.Write(
                    ct => _maxio.Client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand } }
                    }, cancellationToken: ct),
                    async ct =>
                    {
                        var list = await _maxio.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
                        var f = list.Select(x => x.ProductFamily).FirstOrDefault(x => x != null && PlanCatalog.FamilyMatchesBrand(x, brand.Brand));
                        return f == null ? null : new ProductFamilyResponse { ProductFamily = f };
                    });
                family = created.ProductFamily ?? throw new BillingException(502, "The billing system returned no product family.");
            }
        }

        var response = await _maxio.Write(
            ct => _maxio.Client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = family.Id!.Value.ToString(),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Handle = handle,
                        Description = name.Trim(),
                        PriceInCents = (long)decimal.Round(monthlyPrice * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                    }
                }
            }, cancellationToken: ct),
            async ct =>
            {
                try { return await _maxio.Client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct); }
                catch (MaxioAdvancedBilling.Core.Exceptions.ApiException e) when ((int)e.StatusCode == 404) { return null; }
            });

        var p = response.Product;
        return new PlanDto(p.Id!.Value, p.Handle ?? handle, p.Name ?? name, p.Description, (p.PriceInCents ?? 0) / 100m, brand.Brand, family.Id!.Value);
    }

    // ---- currency price ----

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken requestAborted)
    {
        _maxio.Begin(requestAborted);
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new BillingException(400, "currency must be a three-letter currency code.");
        if (price <= 0 || decimal.Round(price, 2) != price) throw new BillingException(400, "price must be a positive amount with at most two decimals.");
        var cur = currency.Trim().ToUpperInvariant();

        var plan = (await _plans.ListPlansAsync()).Plans.FirstOrDefault(p => p.Id == planId)
            ?? throw new BillingException(404, $"Plan {planId} was not found.");

        var site = (await _maxio.Run(ct => _maxio.Client.Sites.ReadSite(cancellationToken: ct))).Site;
        var allowed = (site.NonPrimaryCurrencies ?? new List<string>()).Select(c => c.ToUpperInvariant()).ToList();
        // When the site reports no list at all, leave the decision to Maxio.
        if (site.NonPrimaryCurrencies != null && !allowed.Contains(cur))
            throw new BillingException(422, allowed.Count == 0
                ? $"{cur} cannot be used: no additional currencies are enabled for the billing site."
                : $"{cur} is not an enabled currency; enabled currencies: {string.Join(", ", allowed)}.");

        await using var claim = await _claims.ClaimAsync($"currency:{planId}:{cur}", requestAborted);

        var product = (await _maxio.Run(ct => _maxio.Client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");

        var point = (await ReadPoint(planId, pricePointId)).PricePoint;
        if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
            throw new BillingException(422, "This plan has trial or initial-charge prices; a single currency price cannot cover them.");

        if (point.UseSiteExchangeRate == true)
        {
            // Prices on an exchange-rate price point are computed, so price a fixed copy and make it the default.
            var fixedPoint = await _maxio.Write(
                ct => _maxio.Client.ProductPricePoints.CreateProductPricePoint(new CreateProductPricePointOperationRequest
                {
                    ProductId = planId,
                    Body = new CreateProductPricePointRequest
                    {
                        PricePoint = new CreateProductPricePoint
                        {
                            Name = $"{point.Name ?? "default"}-fixed-{DateTime.UtcNow:yyyyMMddHHmmss}",
                            PriceInCents = point.PriceInCents ?? product.PriceInCents ?? 0,
                            Interval = point.Interval ?? product.Interval ?? 1,
                            IntervalUnit = point.IntervalUnit ?? IntervalUnit.Month,
                            UseSiteExchangeRate = false,
                        }
                    }
                }, cancellationToken: ct),
                async ct => null);
            pricePointId = fixedPoint.PricePoint.Id ?? throw new BillingException(502, "The billing system returned no price point.");
            await _maxio.Write(ct => _maxio.Client.ProductPricePoints.PromoteProductPricePointToDefault(
                new PromoteProductPricePointToDefaultRequest { ProductId = planId, PricePointId = pricePointId }, cancellationToken: ct),
                async ct =>
                {
                    var r = await _maxio.Client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct);
                    return r.Product.DefaultProductPricePointId == pricePointId ? r : null;
                });
            point = (await ReadPoint(planId, pricePointId)).PricePoint;
        }

        var current = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));
        int rowId;
        if (current?.Id == null)
        {
            var created = await _maxio.Write(
                ct => _maxio.Client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new() { Currency = cur, Price = (int)decimal.Round(price, 0, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, cancellationToken: ct),
                async ct =>
                {
                    var r = await ReadPointRaw(planId, pricePointId, ct);
                    var cp = r.PricePoint.CurrencyPrices?.Where(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase)).ToList();
                    return cp is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = cp } : null;
                });
            rowId = created.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase))?.Id
                ?? throw new BillingException(502, "The billing system returned no currency price.");
        }
        else rowId = current.Id.Value;

        // Create takes whole units only; the update call carries the exact amount.
        await _maxio.Write(
            ct => _maxio.Client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = rowId, Price = (double)price } }
                }
            }, cancellationToken: ct),
            async ct =>
            {
                var r = await ReadPointRaw(planId, pricePointId, ct);
                var cp = r.PricePoint.CurrencyPrices?.Where(c => c.Id == rowId && c.Price == (double)price).ToList();
                return cp is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = cp } : null;
            });

        var verify = (await ReadPoint(planId, pricePointId)).PricePoint.CurrencyPrices?
            .FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));
        if (verify?.Price == null || Math.Abs((decimal)verify.Price.Value - price) > 0.005m)
            throw new BillingException(502, "The billing system did not store the requested currency price.");
        return new CurrencyPriceDto(planId, cur, (decimal)verify.Price.Value, pricePointId);
    }

    private Task<ProductPricePointResponse> ReadPoint(int planId, int pricePointId) =>
        _maxio.Run(ct => ReadPointRaw(planId, pricePointId, ct));

    private Task<ProductPricePointResponse> ReadPointRaw(int planId, int pricePointId, CancellationToken ct) =>
        _maxio.Client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = planId,
            PricePointId = pricePointId,
            CurrencyPrices = true,
        }, cancellationToken: ct);
}
