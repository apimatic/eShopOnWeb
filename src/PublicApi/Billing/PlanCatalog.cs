using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Products;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The plans this app offers: Maxio products that are not archived.</summary>
public sealed class PlanCatalog
{
    private const int PerPage = 200;
    private const int MaxPages = 20;
    private readonly MaxioGateway _maxio;

    public PlanCatalog(MaxioGateway maxio) => _maxio = maxio;

    public async Task<PlansResponse> ListAsync(CancellationToken ct)
    {
        var site = await _maxio.Read("ReadSite", (c, o, t) => c.Sites.ReadSite(o, t), ct);
        var currency = site.Site.Currency;
        var response = new PlansResponse();
        var page = 1;
        while (true)
        {
            if (page > MaxPages) { response.Truncated = true; break; }
            var p = page;
            var items = await _maxio.Read("ListProducts",
                (c, o, t) => c.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = PerPage }, o, t), ct);
            if (items.Count == 0) break;
            foreach (var item in items)
            {
                var product = item.Product;
                if (product.ArchivedAt != null || string.IsNullOrEmpty(product.Handle)) continue;
                response.Plans.Add(ToDto(product, currency));
            }
            page++;
        }
        return response;
    }

    /// <summary>The offered plan with this handle; 422 with the reason when there is none.</summary>
    public async Task<PlanDto> GetOfferedAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var all = await ListAsync(ct);
        var plan = all.Plans.FirstOrDefault(p => p.Handle == handle.Trim());
        if (plan == null)
        {
            if (all.Truncated)
                throw new BillingException(502, "The plan list could not be read completely; try again.");
            throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
        }
        return plan;
    }

    public static PlanDto ToDto(Product product, string? currency) => new()
    {
        Id = product.Id ?? 0,
        Handle = product.Handle ?? "",
        Name = product.Name ?? "",
        Brand = product.ProductFamily?.Name,
        MonthlyPrice = (product.PriceInCents ?? 0) / 100m,
        Currency = currency,
        Interval = product.Interval ?? 0,
        IntervalUnit = product.IntervalUnit?.Value
    };
}
