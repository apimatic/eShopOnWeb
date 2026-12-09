using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice, BrandDto Brand);

public record BrandDto(int Id, string Name);

public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

/// <summary>
/// The one definition of "a plan a shopper can subscribe to": an active Maxio product that needs no card,
/// in a product family <c>brand-{id}</c> where <c>id</c> is a brand of the shop's catalog.
/// Maxio is the source of the plans; the shop's catalog is the source of the brands.
/// </summary>
public class PlanCatalog
{
    public const string FamilyHandlePrefix = "brand-";
    private const int MaxPages = 50;
    private const int PerPage = 200;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<PlanCatalog> _logger;

    public PlanCatalog(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, ILogger<PlanCatalog> logger)
    {
        _client = client;
        _brands = brands;
        _logger = logger;
    }

    public static string FamilyHandle(int brandId) => FamilyHandlePrefix + brandId;

    public static bool TryParseBrandId(string? familyHandle, out int brandId)
    {
        brandId = 0;
        return familyHandle is not null
            && familyHandle.StartsWith(FamilyHandlePrefix, StringComparison.Ordinal)
            && int.TryParse(familyHandle.AsSpan(FamilyHandlePrefix.Length), out brandId);
    }

    public async Task<PlansResponse> ListAsync(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);
        var families = await MaxioCalls.RunAsync(_logger, "ListProductFamilies",
            () => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));

        var plans = new List<PlanDto>();
        var truncated = false;
        foreach (var fr in families)
        {
            var family = fr.ProductFamily;
            if (family?.Handle is null || !TryParseBrandId(family.Handle, out var brandId) || !brands.TryGetValue(brandId, out var brandName))
                continue;

            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var products = await MaxioCalls.RunAsync(_logger, "ListProductsForProductFamily",
                    () => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = family.Id!.Value.ToString(),
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct));
                foreach (var pr in products)
                {
                    var p = pr.Product;
                    if (p?.Id is null || p.Handle is null || p.ArchivedAt is not null || p.RequireCreditCard == true) continue;
                    plans.Add(ToDto(p, brandId, brandName));
                }
                if (products.Count < PerPage) break;
            }
        }
        return new PlansResponse(plans, truncated);
    }

    /// <summary>A plan offered to shoppers, by handle; null when it is not offered.</summary>
    public async Task<PlanDto?> FindOfferedAsync(string handle, CancellationToken ct)
    {
        var all = await ListAsync(ct);
        var found = all.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (found is null && all.Truncated)
            throw new BillingException(503, "The plan list is too long to check right now; try again later.");
        return found;
    }

    public async Task<bool> BrandExistsAsync(int brandId, CancellationToken ct) =>
        await _brands.GetByIdAsync(brandId, ct) is not null;

    public async Task<string?> BrandNameAsync(int brandId, CancellationToken ct) =>
        (await _brands.GetByIdAsync(brandId, ct))?.Brand;

    public static PlanDto ToDto(Product p, int brandId, string brandName) =>
        new(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, p.Description,
            (p.PriceInCents ?? 0) / 100m, new BrandDto(brandId, brandName));
}
