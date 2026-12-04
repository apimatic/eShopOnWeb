using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Billing.Services;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice, string Brand, int ProductFamilyId);

public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);

/// <summary>
/// Plans are the non-archived Maxio products in the product families that correspond to the shop's catalog
/// brands (family name or handle = brand name). This list is the only set of plans the app offers.
/// </summary>
public class PlanCatalog
{
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private readonly MaxioGateway _maxio;
    private readonly IReadRepository<CatalogBrand> _brands;

    public PlanCatalog(MaxioGateway maxio, IReadRepository<CatalogBrand> brands)
    {
        _maxio = maxio;
        _brands = brands;
    }

    public static string Slug(string text)
    {
        var s = Regex.Replace(text.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    public static bool FamilyMatchesBrand(ProductFamily f, string brand) =>
        string.Equals(f.Name?.Trim(), brand.Trim(), StringComparison.OrdinalIgnoreCase)
        || string.Equals(f.Handle, Slug(brand), StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<ProductFamily>> ListFamiliesAsync()
    {
        var families = await _maxio.Run(ct => _maxio.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        return families.Select(f => f.ProductFamily).Where(f => f != null && f.Id != null && f.ArchivedAt == null).Select(f => f!).ToList();
    }

    public async Task<PlanList> ListPlansAsync()
    {
        var brands = await _brands.ListAsync();
        var families = await ListFamiliesAsync();
        var plans = new List<PlanDto>();
        var truncated = false;

        foreach (var brand in brands)
        {
            foreach (var family in families.Where(f => FamilyMatchesBrand(f, brand.Brand)))
            {
                for (var page = 1; ; page++)
                {
                    var products = await _maxio.Run(ct => _maxio.Client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest { ProductFamilyId = family.Id!.Value.ToString(), Page = page, PerPage = PerPage }, cancellationToken: ct));
                    foreach (var pr in products)
                    {
                        var p = pr.Product;
                        if (p.Handle == null || p.Id == null || p.ArchivedAt != null) continue;
                        plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, p.Description, (p.PriceInCents ?? 0) / 100m, brand.Brand, family.Id.Value));
                    }
                    if (products.Count < PerPage) break;
                    if (page >= MaxPages) { truncated = true; break; }
                }
            }
        }
        return new PlanList(plans.DistinctBy(p => p.Id).ToList(), truncated);
    }

    /// <summary>Finds a plan by handle in the fresh list, or answers 422.</summary>
    public async Task<PlanDto> RequirePlanByHandleAsync(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var list = await ListPlansAsync();
        var plan = list.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        return plan ?? throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }
}
