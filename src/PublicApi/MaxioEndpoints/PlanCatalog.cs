using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public record PlanView(int Id, string Handle, string Name, string? Description, long? PriceInCents, int? Interval,
    string? IntervalUnit, int? BrandId, string? Brand);

/// <summary>
/// The one place that knows which plans this shop offers. A plan is a Maxio product; a catalog brand is a Maxio
/// product family with the handle <c>eshop-brand-{brandId}</c>. Every plan handle or id a caller supplies is checked
/// against this set before any write.
/// </summary>
public class PlanCatalog
{
    public const string FAMILY_PREFIX = "eshop-brand-";
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 50;

    private readonly MaxioGateway _maxio;
    private readonly IReadRepository<CatalogBrand> _brands;

    public PlanCatalog(MaxioGateway maxio, IReadRepository<CatalogBrand> brands)
    {
        _maxio = maxio;
        _brands = brands;
    }

    public static string FamilyHandle(int brandId) => FAMILY_PREFIX + brandId;

    /// <summary>Walks the products (capped at 50 pages); Truncated is true when the cap cut the walk short.</summary>
    public async Task<(IReadOnlyList<PlanView> Plans, bool Truncated)> ListOfferedAsync()
    {
        var brands = (await _brands.ListAsync()).ToDictionary(b => b.Id, b => b.Brand);
        var plans = new List<PlanView>();
        var truncated = false;

        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES)
            {
                truncated = true;
                break;
            }

            var batch = await _maxio.CallAsync("Products.ListProducts", (c, ct) =>
                c.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: ct));

            foreach (var item in batch)
            {
                var p = item.Product;
                var familyHandle = p.ProductFamily?.Handle;
                if (p.ArchivedAt is not null || p.Id is null || string.IsNullOrEmpty(p.Handle) || familyHandle is null
                    || !familyHandle.StartsWith(FAMILY_PREFIX, StringComparison.Ordinal)
                    || !int.TryParse(familyHandle[FAMILY_PREFIX.Length..], out var brandId)
                    || !brands.TryGetValue(brandId, out var brandName))
                    continue;

                plans.Add(new PlanView(p.Id.Value, p.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents,
                    p.Interval, p.IntervalUnit?.ToString(), brandId, brandName));
            }

            if (batch.Count < PER_PAGE) break;
        }

        return (plans, truncated);
    }

    public async Task<PlanView> RequireByHandleAsync(string handle)
    {
        var (plans, truncated) = await ListOfferedAsync();
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated) throw new MaxioFailure(502, "The plan catalog is too large to verify that plan.");
        throw new MaxioFailure(422, $"Plan '{handle}' is not offered.");
    }

    public async Task<PlanView> RequireByIdAsync(int id)
    {
        var (plans, truncated) = await ListOfferedAsync();
        var plan = plans.FirstOrDefault(p => p.Id == id);
        if (plan is not null) return plan;
        if (truncated) throw new MaxioFailure(502, "The plan catalog is too large to verify that plan.");
        throw new MaxioFailure(404, $"Plan {id} does not exist.");
    }
}
