using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

/// <summary>Staff features: add a plan under a catalog brand, and price a plan in another currency.</summary>
public class PlanAdminService
{
    private const int PricePointsPerPage = 100;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioCaller _maxio;
    private readonly BillingClaims _claims;
    private readonly PlanCatalog _catalog;
    private readonly IRepository<CatalogBrand> _brands;

    public PlanAdminService(
        MaxioAdvancedBillingClient client,
        MaxioCaller maxio,
        BillingClaims claims,
        PlanCatalog catalog,
        IRepository<CatalogBrand> brands)
    {
        _client = client;
        _maxio = maxio;
        _claims = claims;
        _catalog = catalog;
        _brands = brands;
    }

    // ------------------------------------------------------------------ new plan

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? price, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw BillingException.BadRequest("The plan name is required.");
        if (price is null || price <= 0) throw BillingException.BadRequest("The monthly price must be greater than zero.");
        if (decimal.Round(price.Value, 2) != price.Value) throw BillingException.BadRequest("The monthly price can have at most two decimals.");
        if (brandId is null) throw BillingException.BadRequest("The brand is required.");

        var brand = await _brands.GetByIdAsync(brandId.Value, ct)
                    ?? throw BillingException.BadRequest($"Brand {brandId} is not in the catalog.");

        var slug = Slug(name);
        if (slug.Length == 0) throw BillingException.BadRequest("The plan name must contain letters or digits.");
        var familyHandle = PlanCatalog.FamilyHandle(brand.Id);
        var handle = familyHandle + "-" + slug;
        var cents = (long)decimal.Round(price.Value * 100m, 0);

        var claimKey = "plan:" + handle;
        await _claims.ClaimAsync(claimKey, $"A plan named '{name.Trim()}' already exists for this brand.", ct);
        try
        {
            await EnsureFamilyAsync(brand, familyHandle, ct);

            var response = await _maxio.WriteAsync("CreateProduct",
                t => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            Handle = handle,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false
                        }
                    }
                }, cancellationToken: t),
                async t =>
                {
                    try
                    {
                        return await _maxio.CallAsync("ReadProductByHandle",
                            x => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: x), t);
                    }
                    catch (BillingException ex) when (ex.StatusCode == 404)
                    {
                        return null;
                    }
                }, ct);

            var p = response.Product;
            if (p?.Id is null) throw new BillingException(502, "Billing provider returned no plan.", true);
            await _claims.SetResultAsync(claimKey, p.Id.Value.ToString(CultureInfo.InvariantCulture), ct);
            return new PlanDto(p.Id.Value, p.Handle ?? handle, p.Name ?? name.Trim(), (p.PriceInCents ?? cents) / 100m,
                p.Interval ?? 1, p.IntervalUnit?.Value ?? "month", brand.Id, brand.Brand, p.DefaultProductPricePointId);
        }
        catch (BillingException)
        {
            // Maxio refused (or nothing landed): release so the staff member can fix and retry
            await _claims.ReleaseAsync(claimKey);
            throw;
        }
    }

    private async Task EnsureFamilyAsync(CatalogBrand brand, string familyHandle, CancellationToken ct)
    {
        async Task<bool> Exists(CancellationToken t)
        {
            var families = await _maxio.CallAsync("ListProductFamilies",
                x => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: x), t);
            return families.Any(f => f.ProductFamily is { Handle: { } h, ArchivedAt: null }
                                     && string.Equals(h, familyHandle, StringComparison.OrdinalIgnoreCase));
        }

        if (await Exists(ct)) return;
        try
        {
            await _maxio.WriteAsync("CreateProductFamily",
                t => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle }
                    }
                }, cancellationToken: t),
                async t => await Exists(t)
                    ? new ProductFamilyResponse { ProductFamily = new ProductFamily { Handle = familyHandle } } : null, ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 422)
        {
            // two first plans for one brand at once: the other request made the family
            if (!await Exists(ct)) throw;
        }
    }

    // ------------------------------------------------------------------ currency prices

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw BillingException.BadRequest("The currency must be a three-letter ISO code.");
        if (price is null || price <= 0) throw BillingException.BadRequest("The price must be greater than zero.");
        if (decimal.Round(price.Value, 2) != price.Value) throw BillingException.BadRequest("The price can have at most two decimals.");
        var code = currency.Trim().ToUpperInvariant();

        var plan = await _catalog.RequireByIdAsync(planId, ct);
        if (plan.DefaultPricePointId is null)
            throw BillingException.Conflict("The plan has no default price point to price.");
        var pricePointId = plan.DefaultPricePointId.Value;

        var claimKey = $"currency:{planId}:{code}";
        await _claims.ClaimAsync(claimKey, "This currency price is already being set.", ct);
        try
        {
            var existing = await FindCurrencyPriceAsync(planId, pricePointId, code, ct);
            var exact = (double)price.Value;

            Task<CurrencyPricesResponse> Update(int currencyPriceId) =>
                _maxio.WriteAsync("UpdateProductCurrencyPrices",
                    t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = currencyPriceId, Price = exact } }
                        }
                    }, cancellationToken: t),
                    async t => await Settled(planId, pricePointId, code, exact, t), ct);

            CurrencyPricesResponse response;
            if (existing?.Id is { } existingId)
            {
                response = await Update(existingId);
            }
            else
            {
                // create takes whole currency units (an int); a fractional price is then set exactly by an update
                var whole = (int)Math.Round(exact, MidpointRounding.AwayFromZero);
                response = await _maxio.WriteAsync("CreateProductCurrencyPrices",
                    t => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                new CreateProductCurrencyPrice { Currency = code, Price = whole, Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, cancellationToken: t),
                    async t => await Settled(planId, pricePointId, code, whole, t), ct);

                var created = response.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))
                              ?? await FindCurrencyPriceAsync(planId, pricePointId, code, ct);
                if (Math.Abs(whole - exact) > 0.0001 && created?.Id is { } createdId)
                    response = await Update(createdId);
            }

            var applied = response.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))
                          ?? await FindCurrencyPriceAsync(planId, pricePointId, code, ct);
            return new CurrencyPriceDto(planId, code, price.Value, applied?.FormattedPrice);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }
    }

    private async Task<CurrencyPricesResponse?> Settled(int planId, int pricePointId, string code, double expected, CancellationToken ct)
    {
        var found = await FindCurrencyPriceAsync(planId, pricePointId, code, ct);
        return found is not null && found.Price is { } p && Math.Abs(p - expected) < 0.005
            ? new CurrencyPricesResponse { CurrencyPrices = new[] { found } } : null;
    }

    private async Task<CurrencyPrice?> FindCurrencyPriceAsync(int planId, int pricePointId, string code, CancellationToken ct)
    {
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var response = await _maxio.CallAsync("ListProductPricePoints",
                t => _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
                {
                    ProductId = ProductIdModel.Int(planId),
                    Page = p,
                    PerPage = PricePointsPerPage,
                    CurrencyPrices = true
                }, cancellationToken: t), ct);
            var point = response.PricePoints.FirstOrDefault(pp => pp.Id == pricePointId);
            if (point is not null)
                return point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            if (response.PricePoints.Count < PricePointsPerPage) return null;
        }
        throw new BillingException(503, "The price point list is too long to check right now; try again later.");
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }
}
