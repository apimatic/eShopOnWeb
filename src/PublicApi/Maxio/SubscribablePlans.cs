using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Products;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record BrandRef(int? Id, string? Name);

public record PlanDto(int? Id, string? Handle, string? Name, string? Description, long? PriceInCents,
    int? Interval, string? IntervalUnit, BrandRef? Brand);

/// <summary>The plans a shopper can take: not archived and not requiring a card.</summary>
public class SubscribablePlans
{
    public const string BRAND_FAMILY_PREFIX = "brand-";
    private static readonly Regex BrandHandle = new(@"brand-(\d+)$", RegexOptions.Compiled);
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 50;

    public async Task<(List<Product> Plans, bool Truncated)> ListAsync(MaxioAdvancedBillingClient client, CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var items = await client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: ct);
            plans.AddRange(items.Select(i => i.Product).Where(IsSubscribable));
            if (items.Count < PER_PAGE) return (plans, false);
        }
        return (plans, true);
    }

    /// <summary>The plan with this handle, or a 422 problem when the app does not offer it.</summary>
    public async Task<Product> RequireAsync(MaxioAdvancedBillingClient client, string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new MaxioProblem(400, "A plan handle is required.");
        var (plans, _) = await ListAsync(client, ct);
        var plan = plans.FirstOrDefault(p => p.Handle == handle);
        return plan ?? throw new MaxioProblem(422, $"Plan '{handle}' is not one of the plans on offer.");
    }

    public static PlanDto ToDto(Product p)
    {
        BrandRef? brand = null;
        var family = p.ProductFamily;
        if (family != null)
        {
            int? brandId = null;
            var m = family.Handle == null ? null : BrandHandle.Match(family.Handle);
            if (m is { Success: true }) brandId = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            brand = new BrandRef(brandId, family.Name);
        }
        return new PlanDto(p.Id, p.Handle, p.Name, p.Description, p.PriceInCents, p.Interval, p.IntervalUnit?.Value, brand);
    }

    private static bool IsSubscribable(Product p) => p.ArchivedAt == null && p.RequireCreditCard != true;
}
