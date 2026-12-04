using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal Price, long PriceInCents, int BrandId, string Brand);

public record PlanListResult(IReadOnlyList<PlanDto> Plans, bool Truncated);

/// <summary>
/// The plans the shop offers: Maxio products that sit in a product family named for one of the shop's
/// catalog brands (family handle <c>eshop-brand-{CatalogBrand.Id}</c>). Maxio has no brand field on a
/// product, so the brand is stored as the product family.
/// </summary>
public class PlanCatalog
{
    public const string FamilyHandlePrefix = "eshop-brand-";
    private const int PerPage = 200;
    private const int MaxPages = 50;

    private readonly MaxioGateway _maxio;
    private readonly IReadRepository<CatalogBrand> _brands;

    public PlanCatalog(MaxioGateway maxio, IReadRepository<CatalogBrand> brands)
    {
        _maxio = maxio;
        _brands = brands;
    }

    public static string FamilyHandle(int brandId) => FamilyHandlePrefix + brandId;

    public static bool TryBrandIdFromFamilyHandle(string? handle, out int brandId)
    {
        brandId = 0;
        return handle != null && handle.StartsWith(FamilyHandlePrefix, StringComparison.Ordinal)
            && int.TryParse(handle[FamilyHandlePrefix.Length..], out brandId);
    }

    public async Task<PlanListResult> ListAsync(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);
        var plans = new List<PlanDto>();
        var truncated = false;

        for (var page = 1; ; page++)
        {
            if (page > MaxPages)
            {
                truncated = true;
                break;
            }

            var products = await _maxio.RunAsync("ListProducts",
                t => _maxio.Sdk.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: t), ct);

            foreach (var item in products)
            {
                var p = item.Product;
                if (p.ArchivedAt != null || p.Id == null || p.Handle == null) continue;
                if (!TryBrandIdFromFamilyHandle(p.ProductFamily?.Handle, out var brandId) || !brands.TryGetValue(brandId, out var brandName))
                    continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, cents / 100m, cents, brandId, brandName));
            }

            if (products.Count < PerPage) break;
        }

        return new PlanListResult(plans, truncated);
    }

    /// <summary>The plan with this handle, or a 404 when the shop does not offer it.</summary>
    public async Task<PlanDto> RequireByHandleAsync(string handle, CancellationToken ct)
    {
        var all = await ListAsync(ct);
        var plan = all.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
        if (plan == null)
            throw BillingException.NotFound($"No plan with handle '{handle}' is offered by this shop.");
        return plan;
    }

    public async Task<PlanDto> RequireByIdAsync(int planId, CancellationToken ct)
    {
        var all = await ListAsync(ct);
        var plan = all.Plans.FirstOrDefault(p => p.Id == planId);
        if (plan == null)
            throw BillingException.NotFound($"No plan with id {planId} is offered by this shop.");
        return plan;
    }

    public async Task<bool> IsShopPlanHandleAsync(string? productHandle, CancellationToken ct)
    {
        if (productHandle == null) return false;
        var all = await ListAsync(ct);
        return all.Plans.Any(p => string.Equals(p.Handle, productHandle, StringComparison.OrdinalIgnoreCase));
    }
}
