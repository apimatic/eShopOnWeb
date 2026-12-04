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
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record CurrencyPriceDto(int? PlanId, string Currency, decimal Price);

/// <summary>Staff plan management.</summary>
public class AdminPlanService
{
    private readonly MaxioGateway _gw;
    private readonly PlanCatalog _plans;
    private readonly ClaimStore _claims;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly ILogger<AdminPlanService> _logger;

    public AdminPlanService(MaxioGateway gw, PlanCatalog plans, ClaimStore claims, IRepository<CatalogBrand> brands,
        ILogger<AdminPlanService> logger)
    {
        _gw = gw;
        _plans = plans;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    public static string Slug(string name) =>
        Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    // ---- new plan --------------------------------------------------------------------------------------------

    /// <param name="brandId">numeric brand id, when the caller sent one</param>
    /// <param name="brandName">brand name, when the caller sent one</param>
    public async Task<PlanDto> CreatePlanAsync(string name, decimal price, int? brandId, string? brandName, CancellationToken ct)
    {
        // I3: the brand must be one in the shop's catalog; id/name come from the repository row, never the caller.
        var brands = await _brands.ListAsync(ct);
        var byId = brandId is null ? null : brands.FirstOrDefault(b => b.Id == brandId);
        var byName = string.IsNullOrWhiteSpace(brandName) ? null
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brandName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brandId is not null && byId is null || !string.IsNullOrWhiteSpace(brandName) && byName is null)
            throw BillingException.Unprocessable("Unknown brand: it is not in the shop's catalog.");
        if (byId is not null && byName is not null && byId.Id != byName.Id)
            throw BillingException.BadRequest("The brand id and brand name do not refer to the same brand.");
        var brand = byId ?? byName ?? throw BillingException.BadRequest("A brand is required.");

        var slug = Slug(name);
        if (slug.Length == 0) throw BillingException.BadRequest("The plan name must contain letters or digits.");
        var cents = (long)Math.Round(price * 100m, MidpointRounding.AwayFromZero);

        await using var claim = await _claims.ClaimAsync($"plan:{slug}", "Creating this plan", ct);

        var familyHandle = $"{PlanCatalog.BrandFamilyPrefix}{brand.Id}";
        await EnsureFamilyAsync(familyHandle, brand.Brand, ct);

        if (await FindProductAsync(slug, ct) is not null)
            throw BillingException.Conflict($"A plan with handle '{slug}' already exists.");

        Product? product;
        try
        {
            var res = await _gw.RunAsync((c, t) => c.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = $"handle:{familyHandle}",
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Description = name.Trim(),
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = slug,
                    }
                }
            }, cancellationToken: t), ct);
            product = res.Product;
        }
        catch (BillingUnknownOutcomeException)
        {
            product = await FindProductAsync(slug, ct)
                ?? throw new BillingUnknownOutcomeException("The plan may or may not have been created; list the plans before retrying.");
        }
        _logger.LogInformation("Created plan {Handle} in family {Family}", slug, familyHandle);
        return PlanCatalog.ToDto(product, new[] { brand });
    }

    private async Task EnsureFamilyAsync(string handle, string brandName, CancellationToken ct)
    {
        if (await FamilyExistsAsync(handle, ct)) return;
        try
        {
            await _gw.RunAsync((c, t) => c.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
            }, cancellationToken: t), ct);
        }
        catch (BillingException e) when (e is BillingUnknownOutcomeException || e.Status == 422)
        {
            // Unknown outcome, or a racing creator won: the family either exists now or the failure is real.
            if (!await FamilyExistsAsync(handle, ct)) throw;
        }
    }

    private async Task<bool> FamilyExistsAsync(string handle, CancellationToken ct)
    {
        var list = await _gw.RunAsync((c, t) => c.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
        return list.Any(f => string.Equals(f.ProductFamily?.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<Product?> FindProductAsync(string handle, CancellationToken ct)
    {
        try
        {
            var r = await _gw.RunAsync((c, t) => c.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct);
            return r.Product;
        }
        catch (BillingException e) when (e.Status == 404)
        {
            return null;
        }
    }

    // ---- price in another currency ---------------------------------------------------------------------------

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string currency, decimal price, CancellationToken ct)
    {
        currency = currency.Trim().ToUpperInvariant();
        var plan = await _plans.RequireOfferedByIdAsync(planId, ct);                                   // I2

        var site = (await _gw.RunAsync((c, t) => c.Sites.ReadSite(cancellationToken: t), ct)).Site;     // I4
        var allowed = site?.NonPrimaryCurrencies ?? Array.Empty<string>();
        if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw BillingException.Unprocessable($"Currency '{currency}' is not enabled on the billing site.");

        var pricePointId = plan.DefaultProductPricePointId
            ?? throw new BillingException(502, "The plan has no default price point.");

        await using var claim = await _claims.ClaimAsync($"currencyprice:{planId}:{currency}", "Setting this currency price", ct);

        async Task<CurrencyPrice?> ExistingAsync()
        {
            var pp = await _gw.RunAsync((c, t) => c.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: t), ct);
            return pp.PricePoint.CurrencyPrices?.FirstOrDefault(p =>
                string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase) && p.Role == CurrencyPriceRole.Baseline);
        }

        var existing = await ExistingAsync();
        try
        {
            if (existing?.Id is { } existingId)
            {
                await _gw.RunAsync((c, t) => c.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = existingId, Price = (double)price } }
                    }
                }, cancellationToken: t), ct);
            }
            else
            {
                if (price != decimal.Truncate(price))
                    throw BillingException.Unprocessable("The price must be a whole number of currency units for a currency that has no price yet.");
                await _gw.RunAsync((c, t) => c.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new() { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, cancellationToken: t), ct);
            }
        }
        catch (BillingUnknownOutcomeException)
        {
            var settled = await ExistingAsync();
            if (settled?.Price is not { } p || (decimal)p != price)
                throw new BillingUnknownOutcomeException("The currency price may or may not have been saved; read the plan before retrying.");
        }
        _logger.LogInformation("Plan {PlanId}: {Currency} price set", planId, currency);
        return new CurrencyPriceDto(planId, currency, price);
    }
}
