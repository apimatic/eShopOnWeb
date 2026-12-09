using System.Collections.Generic;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Products;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The plans this shop offers: every non-archived Maxio product.</summary>
public class PlanCatalog
{
    private const int PerPage = 200;
    private const int MaxPages = 50;

    private readonly MaxioGateway _gateway;

    public PlanCatalog(MaxioGateway gateway) => _gateway = gateway;

    /// <summary>Walks the product list. Truncated = the page cap was hit and the list is incomplete.</summary>
    public async Task<(IReadOnlyList<Product> Plans, bool Truncated)> ListAsync()
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var products = await _gateway.Read((c, o, ct) => c.Products.ListProducts(
                new ListProductsRequest { IncludeArchived = false, Page = p, PerPage = PerPage }, o, ct));
            foreach (var item in products)
            {
                var product = item.Product;
                if (product != null && product.ArchivedAt == null && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(product);
            }
            if (products.Count < PerPage)
                return (plans, false);
        }
        return (plans, true);
    }

    /// <summary>The offered plan with this handle. A truncated catalog cannot vouch for a handle: 409.</summary>
    public async Task<Product> RequireOffered(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingFailure(422, "planHandle is required.");
        var (plans, truncated) = await ListAsync();
        foreach (var plan in plans)
            if (string.Equals(plan.Handle, handle, System.StringComparison.Ordinal))
                return plan;
        if (truncated)
            throw new BillingFailure(409, "The plan catalog is too large to verify this plan right now.");
        throw new BillingFailure(422, $"'{handle}' is not a plan that is offered.");
    }

    public static PlanDto ToDto(Product p)
    {
        int? brandId = null;
        const string prefix = "eshop-brand-";
        var fh = p.ProductFamily?.Handle;
        if (fh != null && fh.StartsWith(prefix) && int.TryParse(fh[prefix.Length..], out var id))
            brandId = id;
        return new PlanDto(p.Id, p.Handle, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value, brandId,
            p.ProductFamily?.Name, p.DefaultProductPricePointId);
    }
}
