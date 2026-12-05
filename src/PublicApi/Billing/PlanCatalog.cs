using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(
    int Id,
    string Handle,
    string Name,
    decimal Price,
    int Interval,
    string IntervalUnit,
    int BrandId,
    string BrandName,
    int? DefaultPricePointId);

public record OfferedPlans(IReadOnlyList<PlanDto> Plans, bool Truncated);

/// <summary>
/// The plans this shop offers. Each catalog brand maps to one Maxio product family
/// (handle derived from the brand id); a plan is a non-archived product in such a family.
/// Products in any other family are never offered.
/// </summary>
public class PlanCatalog
{
    public const string FamilyHandlePrefix = "eshop-brand-";
    private const int PerPage = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioCaller _maxio;
    private readonly IRepository<CatalogBrand> _brands;

    public PlanCatalog(MaxioAdvancedBillingClient client, MaxioCaller maxio, IRepository<CatalogBrand> brands)
    {
        _client = client;
        _maxio = maxio;
        _brands = brands;
    }

    public static string FamilyHandle(int brandId) => FamilyHandlePrefix + brandId;

    public async Task<OfferedPlans> GetOfferedAsync(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var families = await _maxio.CallAsync("ListProductFamilies",
            t => _client.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t), ct);

        var familyHandles = families
            .Select(f => f.ProductFamily)
            .Where(f => f?.Handle is not null && f.ArchivedAt is null)
            .Select(f => f!.Handle!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var plans = new List<PlanDto>();
        var truncated = false;
        foreach (var brand in brands.Where(b => familyHandles.Contains(FamilyHandle(b.Id))))
        {
            var (brandPlans, cut) = await ListFamilyAsync(brand, ct);
            plans.AddRange(brandPlans);
            truncated |= cut;
        }
        return new OfferedPlans(plans, truncated);
    }

    /// <summary>Finds an offered plan by handle. A truncated listing that lacks the handle is a 503, not "not offered".</summary>
    public async Task<PlanDto> RequireByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw BillingException.BadRequest("The plan handle is required.");
        var offered = await GetOfferedAsync(ct);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is not null) return plan;
        if (offered.Truncated)
            throw new BillingException(503, "The plan list is too long to check right now; try again later.");
        throw BillingException.NotFound($"Plan '{handle}' is not offered.");
    }

    public async Task<PlanDto> RequireByIdAsync(int planId, CancellationToken ct)
    {
        var offered = await GetOfferedAsync(ct);
        var plan = offered.Plans.FirstOrDefault(p => p.Id == planId);
        if (plan is not null) return plan;
        if (offered.Truncated)
            throw new BillingException(503, "The plan list is too long to check right now; try again later.");
        throw BillingException.NotFound($"Plan {planId} is not offered.");
    }

    public async Task<(List<PlanDto> Plans, bool Truncated)> ListFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> products;
            try
            {
                products = await _maxio.CallAsync("ListProductsForProductFamily",
                    t => _client.ProductFamilies.ListProductsForProductFamily(
                        new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = "handle:" + FamilyHandle(brand.Id),
                            Page = page,
                            PerPage = PerPage
                        }, cancellationToken: t), ct);
            }
            catch (BillingException ex) when (ex.StatusCode == 404)
            {
                return (plans, false); // the family vanished between the two reads: it offers nothing
            }

            foreach (var p in products.Select(r => r.Product))
            {
                if (p is null || p.ArchivedAt is not null || p.Id is null || p.Handle is null) continue;
                plans.Add(new PlanDto(
                    p.Id.Value,
                    p.Handle,
                    p.Name ?? p.Handle,
                    (p.PriceInCents ?? 0) / 100m,
                    p.Interval ?? 1,
                    p.IntervalUnit?.Value ?? "month",
                    brand.Id,
                    brand.Brand,
                    p.DefaultProductPricePointId));
            }
            if (products.Count < PerPage) return (plans, false);
        }
        return (plans, true);
    }
}
