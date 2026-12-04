using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class MaxioBillingService
{
    private const int PlanPageSize = 200;
    private const int PlanPageCap = 50;

    public static string FamilyHandle(int brandId) => $"eshop-brand-{brandId}";

    public static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    public static string PlanHandle(int brandId, string name) => $"eshop-b{brandId}-{Slug(name)}";

    private sealed record OfferedPlan(Product Product, int BrandId, string BrandName);
    private sealed record OfferedSet(List<OfferedPlan> Plans, bool Complete);

    private static PlanDto ToDto(OfferedPlan p) => new(
        p.Product.Id ?? 0, p.Product.Handle ?? string.Empty, p.Product.Name ?? string.Empty, p.BrandId, p.BrandName,
        (p.Product.PriceInCents ?? 0) / 100m, p.Product.Interval, p.Product.IntervalUnit?.Value);

    /// <summary>
    /// The plans this shop offers: the non-archived products of the Maxio product family of every brand
    /// currently in the catalog. This is the only legal set for a plan handle or plan id.
    /// </summary>
    private async Task<OfferedSet> OfferedAsync(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var families = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        var familyIds = families
            .Select(f => f.ProductFamily)
            .Where(f => f?.Handle != null && f.Id != null && f.ArchivedAt == null)
            .GroupBy(f => f!.Handle!)
            .ToDictionary(g => g.Key, g => g.First()!.Id!.Value);

        var plans = new List<OfferedPlan>();
        var complete = true;
        foreach (var brand in brands)
        {
            if (!familyIds.TryGetValue(FamilyHandle(brand.Id), out var familyId)) continue;
            var page = 1;
            while (true)
            {
                IReadOnlyList<ProductResponse> items;
                try
                {
                    items = await CallTyped<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(
                        () => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                            Page = page,
                            PerPage = PlanPageSize,
                        }, cancellationToken: ct),
                        e => e.TryGetString(out var s) ? s : null);
                }
                catch (MaxioNotFoundException)
                {
                    break; // the family vanished: it offers nothing
                }
                plans.AddRange(items.Where(i => i.Product.ArchivedAt == null).Select(i => new OfferedPlan(i.Product, brand.Id, brand.Brand)));
                if (items.Count < PlanPageSize) break;
                if (++page > PlanPageCap) { complete = false; break; }
            }
        }
        return new OfferedSet(plans, complete);
    }

    private async Task<OfferedPlan> RequireOfferedHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var offered = await OfferedAsync(ct);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan != null) return plan;
        if (!offered.Complete) throw new BillingException(502, "The list of plans could not be read completely; try again.");
        throw new BillingException(404, $"'{handle}' is not a plan this shop offers.");
    }

    // ------------------------------------------------------------ feature 1: plans

    public async Task<(List<PlanDto> Plans, bool Complete)> ListPlansAsync(CancellationToken ct)
    {
        var offered = await OfferedAsync(ct);
        return (offered.Plans.Select(ToDto).OrderBy(p => p.BrandName).ThenBy(p => p.Name).ToList(), offered.Complete);
    }

    // ------------------------------------------------------------ feature 8: staff add a plan

    public async Task<(PlanDto Plan, bool Created)> CreatePlanAsync(string? name, decimal monthlyPrice, int brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || Slug(name).Length == 0) throw new BillingException(400, "name is required and must contain letters or digits.");
        if (monthlyPrice < 0) throw new BillingException(400, "monthlyPrice cannot be negative.");
        if (decimal.Round(monthlyPrice, 2) != monthlyPrice) throw new BillingException(400, "monthlyPrice can have at most two decimals.");
        name = name.Trim();

        var brand = (await _brands.ListAsync(ct)).FirstOrDefault(b => b.Id == brandId)
            ?? throw new BillingException(400, $"brandId {brandId} is not a brand in the shop's catalog.");
        var priceInCents = checked((long)(monthlyPrice * 100m));
        var handle = PlanHandle(brand.Id, name);

        var familyId = await EnsureFamilyAsync(brand, ct);

        var (plan, created) = await ClaimedAsync<PlanDto>($"plan:{brand.Id}:{Slug(name)}",
            async c =>
            {
                try
                {
                    var created = await CallTyped<ProductResponse, CreateProductError>(
                        () => _client.Products.CreateProduct(new CreateProductRequest
                        {
                            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                            Body = new CreateOrUpdateProductRequest
                            {
                                Product = new CreateOrUpdateProduct
                                {
                                    Name = name,
                                    Description = name,
                                    PriceInCents = priceInCents,
                                    Interval = 1,
                                    IntervalUnit = IntervalUnit.Month,
                                    Handle = handle,
                                    RequireCreditCard = false,
                                },
                            },
                        }, cancellationToken: c),
                        e => e.TryGetErrorListResponse1(out var l) ? Joined(l.Errors) : null);
                    _log.LogInformation("Plan {Handle} created as product {Id}", handle, created.Product.Id);
                    return created.Product.Id ?? throw new BillingException(502, "Maxio did not return the new plan's id.");
                }
                catch (BillingException ex) when (ex.Status == 422 && !ex.OutcomeUnknown)
                {
                    // The handle is taken: the plan exists already. That is what the caller wanted.
                    var existing = await FindProductByHandleAsync(handle, c);
                    if (existing?.Id == null) throw;
                    return existing.Id.Value;
                }
            },
            async (id, c) => await ReadPlanAsync(id, brand, handle, c),
            async c => (await FindProductByHandleAsync(handle, c))?.Id,
            ct);

        if (!created && plan.MonthlyPrice != monthlyPrice)
            throw new BillingException(409, $"Plan '{name}' already exists in this brand with a monthly price of {plan.MonthlyPrice.ToString(CultureInfo.InvariantCulture)}.");
        return (plan, created);
    }

    private async Task<Product?> FindProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            var r = await CallRaw(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct));
            return r.Product;
        }
        catch (MaxioNotFoundException) { return null; }
    }

    private async Task<PlanDto> ReadPlanAsync(long productId, CatalogBrand brand, string handle, CancellationToken ct)
    {
        var product = await FindProductByHandleAsync(handle, ct)
            ?? throw new BillingException(502, "Maxio does not return the plan that was just created.");
        return ToDto(new OfferedPlan(product, brand.Id, brand.Brand));
    }

    private async Task<int> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FamilyHandle(brand.Id);
        async Task<long?> Find(CancellationToken c)
        {
            var families = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c));
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle && f.ArchivedAt == null)?.Id;
        }

        var existing = await Find(ct);
        if (existing != null) return (int)existing.Value;

        var (id, _) = await ClaimedAsync($"family:{brand.Id}",
            async c =>
            {
                try
                {
                    var created = await CallTyped<ProductFamilyResponse, CreateProductFamilyError>(
                        () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest
                            {
                                ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle },
                            },
                        }, cancellationToken: c),
                        e => e.TryGetErrorListResponse1(out var l) ? Joined(l.Errors) : null);
                    return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio did not return the new family's id.");
                }
                catch (BillingException ex) when (ex.Status == 422 && !ex.OutcomeUnknown)
                {
                    // Handle taken: another request made the family first. Use theirs.
                    var again = await Find(c);
                    if (again == null) throw;
                    return again.Value;
                }
            },
            (fid, c) => Task.FromResult((int)fid),
            Find,
            ct);
        return id;
    }
}
