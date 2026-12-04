using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record OfferedPlan(int Id, string Handle, string Name, decimal MonthlyPrice, int BrandId, string Brand, string? Description);

public record OfferedPlans(IReadOnlyList<OfferedPlan> Plans, bool Truncated);

/// <summary>
/// The plans this shop offers: Maxio products that sit in a product family belonging to a brand of the shop's catalog.
/// Every endpoint that accepts a plan from a caller checks it against this set before it writes.
/// </summary>
public class PlanCatalog
{
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private static readonly Regex FamilyHandle = new("^eshop-brand-(\\d+)$", RegexOptions.Compiled);

    private readonly MaxioGateway _gateway;
    private readonly IRepository<CatalogBrand> _brands;

    public PlanCatalog(MaxioGateway gateway, IRepository<CatalogBrand> brands)
    {
        _gateway = gateway;
        _brands = brands;
    }

    public static string BrandFamilyHandle(int brandId) => $"eshop-brand-{brandId}";

    public async Task<OfferedPlans> ListOfferedAsync(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);
        var plans = new List<OfferedPlan>();
        bool truncated = false;

        for (int page = 1; page <= MaxPages; page++)
        {
            var batch = await _gateway.CallRawAsync(() => _gateway.Client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PerPage, IncludeArchived = false }, cancellationToken: ct));

            foreach (var item in batch)
            {
                var product = item.Product;
                var match = FamilyHandle.Match(product.ProductFamily?.Handle ?? string.Empty);
                if (!match.Success || product.Id is not int id || product.Handle is not string handle) continue;
                int brandId = int.Parse(match.Groups[1].Value);
                if (!brands.TryGetValue(brandId, out var brandName)) continue;
                if (product.RequireCreditCard == true) continue;

                plans.Add(new OfferedPlan(id, handle, product.Name ?? handle, (product.PriceInCents ?? 0) / 100m, brandId, brandName, null));
            }

            if (batch.Count < PerPage) break;
            if (page == MaxPages) truncated = true;
        }

        return new OfferedPlans(plans, truncated);
    }

    public async Task<OfferedPlan> RequireOfferedAsync(string handle, CancellationToken ct)
    {
        var offered = await ListOfferedAsync(ct);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        if (offered.Truncated) throw new MaxioException(503, "The plan catalogue is too large to check right now.");
        throw new MaxioException(404, $"Plan '{handle}' is not offered.");
    }

    public async Task<OfferedPlan> RequireOfferedByIdAsync(int planId, CancellationToken ct)
    {
        var offered = await ListOfferedAsync(ct);
        var plan = offered.Plans.FirstOrDefault(p => p.Id == planId);
        if (plan != null) return plan;
        if (offered.Truncated) throw new MaxioException(503, "The plan catalogue is too large to check right now.");
        throw new MaxioException(404, $"Plan {planId} is not offered.");
    }
}
