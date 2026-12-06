using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.Extensions.Caching.Memory;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The plans this application offers: non-archived Maxio products that need no card (a shopper subscribes without card
/// details). The same read backs GET /api/plans and every plan-handle check on subscribe and switch.
/// </summary>
public class PlanCatalog
{
    private const int PerPage = 200;
    private const int MaxPages = 25;   // app cap; hitting it is reported as Truncated, never silently

    private readonly MaxioGateway _gateway;
    private readonly IMemoryCache _cache;

    public PlanCatalog(MaxioGateway gateway, IMemoryCache cache)
    {
        _gateway = gateway;
        _cache = cache;
    }

    public record ProductPage(IReadOnlyList<Product> Products, bool Truncated);

    /// <summary>Every non-archived product (all pages up to the cap).</summary>
    public async Task<ProductPage> ListProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _gateway.Read(() => _gateway.Client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct));
            if (batch.Count == 0) return new ProductPage(all, false);
            all.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt == null));
            if (batch.Count < PerPage) return new ProductPage(all, false);
        }
        return new ProductPage(all, true);
    }

    /// <summary>The offered plans, plus whether the read was cut short.</summary>
    public async Task<ProductPage> OfferedAsync(CancellationToken ct)
    {
        var all = await ListProductsAsync(ct);
        return new ProductPage(all.Products.Where(p => p.RequireCreditCard != true && !string.IsNullOrEmpty(p.Handle)).ToList(), all.Truncated);
    }

    /// <summary>Finds an offered plan by handle, or throws the 4xx the caller should get.</summary>
    public async Task<Product> RequireOfferedAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var offered = await OfferedAsync(ct);
        var plan = offered.Products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan != null) return plan;
        if (offered.Truncated)
            throw new BillingException(503, "The plan list could not be read in full; try again later.");
        throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    /// <summary>Site facts (cached briefly): collection methods and currencies depend on them.</summary>
    public Task<Site> SiteAsync(CancellationToken ct) =>
        _cache.GetOrCreateAsync("maxio:site", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            var response = await _gateway.Read(() => _gateway.Client.Sites.ReadSite(cancellationToken: ct));
            return response.Site;
        })!;
}
