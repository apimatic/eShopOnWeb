using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int? Id, string? Handle, string? Name, decimal? Price, string? Brand);

public record PlanListResult(IReadOnlyList<PlanDto> Plans, bool Truncated);

/// <summary>The plans this application offers: the non-archived products on the configured Maxio site.</summary>
public class PlanCatalog
{
    public const string BrandFamilyPrefix = "eshop-brand-";
    private const int PerPage = 200;
    private const int MaxPages = 25;

    private readonly MaxioGateway _gateway;
    private readonly IRepository<CatalogBrand> _brands;

    public PlanCatalog(MaxioGateway gateway, IRepository<CatalogBrand> brands)
    {
        _gateway = gateway;
        _brands = brands;
    }

    /// <summary>Walks the product pages. <c>Truncated</c> is true when the page cap stopped the walk.</summary>
    public async Task<(IReadOnlyList<Product> Products, bool Truncated)> GetOfferedAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var batch = await _gateway.RunAsync((c, t) => c.Products.ListProducts(
                new ListProductsRequest { Page = p, PerPage = PerPage }, cancellationToken: t), ct);
            all.AddRange(batch.Select(b => b.Product).Where(x => x.ArchivedAt is null));
            if (batch.Count < PerPage)
            {
                return (all, false);
            }
        }
        return (all, true);
    }

    public async Task<PlanListResult> ListAsync(CancellationToken ct)
    {
        var (products, truncated) = await GetOfferedAsync(ct);
        var brands = await _brands.ListAsync(ct);
        return new PlanListResult(products.Select(p => ToDto(p, brands)).ToList(), truncated);
    }

    /// <summary>Invariant I1/I2: the handle (or id) must be a plan this app offers, not merely a product that exists.</summary>
    public async Task<Product> RequireOfferedByHandleAsync(string handle, CancellationToken ct)
    {
        var (products, truncated) = await GetOfferedAsync(ct);
        var hit = products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
        if (hit is not null) return hit;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to check right now; try again later.");
        throw BillingException.NotFound($"Plan '{handle}' is not offered.");
    }

    public async Task<Product> RequireOfferedByIdAsync(int id, CancellationToken ct)
    {
        var (products, truncated) = await GetOfferedAsync(ct);
        var hit = products.FirstOrDefault(p => p.Id == id);
        if (hit is not null) return hit;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to check right now; try again later.");
        throw BillingException.NotFound($"Plan {id} is not offered.");
    }

    public static PlanDto ToDto(Product p, IReadOnlyList<CatalogBrand> brands)
    {
        string? brand = null;
        var fh = p.ProductFamily?.Handle;
        if (fh is not null && fh.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)
            && int.TryParse(fh[BrandFamilyPrefix.Length..], out var brandId))
        {
            brand = brands.FirstOrDefault(b => b.Id == brandId)?.Brand;
        }
        return new PlanDto(p.Id, p.Handle, p.Name, p.PriceInCents is null ? null : p.PriceInCents / 100m, brand);
    }
}
