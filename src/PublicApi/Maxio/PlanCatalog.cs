using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record Plan(
    int Id,
    string Handle,
    string Name,
    decimal Price,
    int? Interval,
    string? IntervalUnit,
    int BrandId,
    string Brand,
    int FamilyId,
    int? DefaultPricePointId);

public record PlanListing(IReadOnlyList<Plan> Plans, bool Truncated);

/// <summary>
/// The plans this application offers: non-archived Maxio products of the product families whose name is
/// one of the shop's catalog brands. Every write that takes a plan is validated against this one read.
/// </summary>
public class PlanCatalog
{
    private const int PerPage = 200;
    private const int MaxPagesPerFamily = 25;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IRepository<CatalogBrand> _brands;

    public PlanCatalog(MaxioAdvancedBillingClient client, IRepository<CatalogBrand> brands)
    {
        _client = client;
        _brands = brands;
    }

    public async Task<PlanListing> ListAsync(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        if (brands.Count == 0) return new PlanListing([], false);

        var families = await MaxioCall.Run(() => _client.ProductFamilies.ListProductFamilies(
            new ListProductFamiliesRequest(), cancellationToken: ct));

        var plans = new List<Plan>();
        var truncated = false;

        foreach (var familyResponse in families)
        {
            var family = familyResponse.ProductFamily;
            if (family?.Id is null || family.Name is null || family.ArchivedAt is not null) continue;
            var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, family.Name, StringComparison.OrdinalIgnoreCase));
            if (brand is null) continue;

            for (var page = 1; ; page++)
            {
                if (page > MaxPagesPerFamily) { truncated = true; break; }

                var products = await MaxioCall.Run<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>, MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>(
                    () => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = family.Id.Value.ToString(),
                        Page = page,
                        PerPage = PerPage,
                        IncludeArchived = false,
                    }, cancellationToken: ct),
                    e => e.TryGetString(out var s) ? s : null);

                foreach (var pr in products)
                {
                    var p = pr.Product;
                    if (p?.Id is null || p.Handle is null || p.ArchivedAt is not null) continue;
                    plans.Add(new Plan(
                        p.Id.Value, p.Handle, p.Name ?? p.Handle, (p.PriceInCents ?? 0) / 100m,
                        p.Interval, p.IntervalUnit?.Value, brand.Id, brand.Brand, family.Id.Value,
                        p.DefaultProductPricePointId));
                }

                if (products.Count < PerPage) break;
            }
        }

        return new PlanListing(plans, truncated);
    }

    /// <summary>A handle a caller supplied must be one the listing returns.</summary>
    public async Task<Plan> RequireByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var listing = await ListAsync(ct);
        var plan = listing.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is not null) return plan;
        if (listing.Truncated)
            throw new BillingException(503, "The plan list is too long to look the plan up completely; try again later.");
        throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    public async Task<Plan> RequireByIdAsync(int planId, CancellationToken ct)
    {
        var listing = await ListAsync(ct);
        var plan = listing.Plans.FirstOrDefault(p => p.Id == planId);
        if (plan is not null) return plan;
        if (listing.Truncated)
            throw new BillingException(503, "The plan list is too long to look the plan up completely; try again later.");
        throw new BillingException(404, $"Plan {planId} does not exist.");
    }
}
