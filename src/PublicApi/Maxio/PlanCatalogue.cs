using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Requests.ProductFamilies;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, decimal Price, int? BrandId, string Brand);

public record PlansResult(List<PlanDto> Plans, bool Truncated);

/// <summary>
/// The plans this shop offers: non-archived Maxio products, no card required, in the product families
/// derived from catalog brands (handle <c>eshop-brand-{brandId}</c>). Every handle or plan id the app
/// accepts must come from this one read.
/// </summary>
public class PlanCatalogue
{
    public const string FAMILY_PREFIX = "eshop-brand-";
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 25;

    private readonly MaxioGateway _maxio;

    public PlanCatalogue(MaxioGateway maxio) => _maxio = maxio;

    public static string FamilyHandle(int brandId) => FAMILY_PREFIX + brandId.ToString(CultureInfo.InvariantCulture);

    public async Task<PlansResult> ReadAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        var families = await _maxio.Call("ListProductFamilies", () =>
            _maxio.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));

        foreach (var wrapper in families)
        {
            var family = wrapper.ProductFamily;
            if (family?.Id == null || family.ArchivedAt != null ||
                family.Handle == null || !family.Handle.StartsWith(FAMILY_PREFIX, StringComparison.Ordinal))
                continue;
            int? brandId = int.TryParse(family.Handle[FAMILY_PREFIX.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var b) ? b : null;

            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) { truncated = true; break; }
                var products = await _maxio.Call("ListProductsForProductFamily", () =>
                    _maxio.Client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = family.Id.Value.ToString(CultureInfo.InvariantCulture),
                        Page = page,
                        PerPage = PER_PAGE,
                    }, cancellationToken: ct));
                foreach (var pw in products)
                {
                    var p = pw.Product;
                    if (p.Id == null || p.Handle == null || p.ArchivedAt != null || p.RequireCreditCard == true) continue;
                    var cents = p.PriceInCents ?? 0;
                    plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, cents, cents / 100m, brandId, family.Name ?? ""));
                }
                if (products.Count < PER_PAGE) break;
            }
        }
        return new PlansResult(plans, truncated);
    }

    /// <summary>Reads the catalogue for a decision; an incomplete read is never used to decide.</summary>
    public async Task<List<PlanDto>> ReadCompleteAsync(CancellationToken ct)
    {
        var result = await ReadAsync(ct);
        if (result.Truncated)
            throw new BillingException(502, "The plan list could not be read completely; try again later.");
        return result.Plans;
    }
}
