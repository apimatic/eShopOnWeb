using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int BrandId, string Brand);

public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);

/// <summary>
/// The plans this shop offers: Maxio products that are not archived, need no card, and sit in a product family
/// named for one of the shop's catalog brands (handle "eshop-brand-{brandId}").
/// </summary>
public class PlanCatalog
{
    public const string FamilyPrefix = "eshop-brand-";
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly Regex FamilyHandle = new("^" + FamilyPrefix + "(\\d+)$", RegexOptions.Compiled);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;

    public PlanCatalog(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands)
    {
        _client = client;
        _brands = brands;
    }

    public static string FamilyHandleFor(int brandId) => FamilyPrefix + brandId;

    public async Task<IReadOnlyList<CatalogBrand>> BrandsAsync(CancellationToken ct) => await _brands.ListAsync(ct);

    public async Task<PlanList> ListAsync(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);
        var plans = new List<PlanDto>();
        var truncated = true;
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct);
            foreach (var wrapper in products)
            {
                var p = wrapper.Product;
                if (p.Id is null || p.Handle is null || p.ArchivedAt is not null || p.RequireCreditCard == true) continue;
                var match = FamilyHandle.Match(p.ProductFamily?.Handle ?? "");
                if (!match.Success || !int.TryParse(match.Groups[1].Value, out var brandId)) continue;
                if (!brands.TryGetValue(brandId, out var brandName)) continue;
                plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, (p.PriceInCents ?? 0) / 100m, brandId, brandName));
            }
            if (products.Count < PerPage) { truncated = false; break; }
        }
        return new PlanList(plans, truncated);
    }

    /// <summary>A plan the shopper may subscribe to, by handle; 404 when it is not one this shop offers.</summary>
    public async Task<PlanDto> GetByHandleAsync(string handle, CancellationToken ct)
    {
        var list = await ListAsync(ct);
        var plan = list.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (list.Truncated) throw new BillingException(503, "The plan list is too large to check right now.");
        throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    public async Task<PlanDto> GetByIdAsync(int planId, CancellationToken ct)
    {
        var list = await ListAsync(ct);
        var plan = list.Plans.FirstOrDefault(p => p.Id == planId);
        if (plan is not null) return plan;
        if (list.Truncated) throw new BillingException(503, "The plan list is too large to check right now.");
        throw new BillingException(404, $"Plan {planId} does not exist.");
    }
}
