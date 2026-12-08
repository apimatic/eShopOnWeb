using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>All Maxio calls of the subscription feature set, with ownership and validation rules.</summary>
public partial class MaxioBillingService
{
    private const int PerPage = 200;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _db = db;
        _users = users;
        _log = log;
    }

    // ---------- plumbing ----------

    /// <summary>One bounded, translated Maxio call. Writes never retry inside the SDK.</summary>
    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try { return await call(cts.Token); }
        catch (Exception ex) when (ex is not BillingException) { throw MaxioErrors.Translate(ex, write); }
    }

    private static int Cents(decimal price) => checked((int)(price * 100));

    private static async Task<(List<T> Items, bool Truncated)> Paged<T>(Func<int, Task<IReadOnlyList<T>>> fetch, int maxPages)
    {
        var all = new List<T>();
        for (var page = 1; page <= maxPages; page++)
        {
            var batch = await fetch(page);
            all.AddRange(batch);
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private Task<(List<ProductResponse> Items, bool Truncated)> ReadAllProducts(CancellationToken ct) =>
        Call(async t => await Paged(page =>
            _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: t), 50), false, ct);

    // ---------- plans ----------

    /// <summary>The plans list: non-archived Maxio products whose family is named after a catalog brand.</summary>
    public async Task<IReadOnlyList<PlanDto>> GetPlansAsync(CancellationToken ct)
    {
        var (plans, _) = await PlansWithPricePointAsync(ct);
        return plans.Select(p => p.Plan).ToList();
    }

    private async Task<(List<(PlanDto Plan, int? PricePointId)>, bool)> PlansWithPricePointAsync(CancellationToken ct)
    {
        var brands = await _db.CatalogBrands.AsNoTracking().Select(b => b.Brand).ToListAsync(ct);
        var (products, truncated) = await ReadAllProducts(ct);
        if (truncated) throw new BillingException(502, "The plan list is too large to read completely.");
        var plans = products
            .Select(p => p.Product)
            .Where(p => p is { Id: not null, Handle: not null } && p.ArchivedAt is null
                        && p.ProductFamily?.Name is { } fam
                        && brands.Contains(fam, StringComparer.OrdinalIgnoreCase))
            .Select(p => (new PlanDto(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m, p.ProductFamily!.Name!),
                          p.DefaultProductPricePointId))
            .ToList();
        return (plans, false);
    }

    private async Task<PlanDto> RequirePlanByHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var plan = (await GetPlansAsync(ct)).FirstOrDefault(p => p.Handle == handle);
        return plan ?? throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.MonthlyPrice is null || req.MonthlyPrice < 0) throw new BillingException(400, "monthlyPrice must be zero or more.");
        if (decimal.Round(req.MonthlyPrice.Value, 2) != req.MonthlyPrice.Value) throw new BillingException(400, "monthlyPrice allows at most 2 decimals.");
        if (req.BrandId is null) throw new BillingException(400, "brandId is required.");
        var brand = await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == req.BrandId, ct)
                    ?? throw new BillingException(422, $"Brand {req.BrandId} is not a brand of the shop catalog.");

        var slug = Regex.Replace(req.Name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var handle = $"b{brand.Id}-{slug}";
        var familyHandle = $"brand-{brand.Id}";

        // claim first, then call Maxio
        _db.PlanCreationClaims.Add(new PlanCreationClaim { Handle = handle });
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            throw new BillingException(409, "A plan with this name and brand already exists or is being created.");
        }

        try
        {
            await EnsureFamilyAsync(brand.Brand, familyHandle, ct);
            ProductResponse created;
            try
            {
                created = await Call(t => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = req.Name.Trim(),
                            Handle = handle,
                            Description = req.Name.Trim(),
                            PriceInCents = Cents(req.MonthlyPrice.Value),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        }
                    }
                }, NoRetry, t), true, ct);
            }
            catch (BillingException b) when (b.OutcomeUnknown)
            {
                created = await SettleProductAsync(handle);
            }
            var p = created.Product;
            return new PlanDto(p.Id ?? 0, p.Handle ?? handle, p.Name ?? req.Name, (p.PriceInCents ?? 0) / 100m, brand.Brand);
        }
        catch (BillingException b) when (!b.OutcomeUnknown)
        {
            var c = await _db.PlanCreationClaims.FindAsync(handle);
            if (c != null) { _db.PlanCreationClaims.Remove(c); await _db.SaveChangesAsync(CancellationToken.None); }
            throw;
        }
    }

    private async Task<ProductResponse> SettleProductAsync(string handle)
    {
        try
        {
            return await Call(t => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), false, CancellationToken.None);
        }
        catch (BillingException)
        {
            _log.LogError("Unknown outcome creating product {Handle}", handle);
            throw new BillingException(504, "The outcome of the plan creation is unknown; check the plans list before retrying.", true);
        }
    }

    private async Task EnsureFamilyAsync(string brandName, string familyHandle, CancellationToken ct)
    {
        async Task<bool> Exists()
        {
            var fams = await Call(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), false, ct);
            return fams.Any(f => f.ProductFamily?.Handle == familyHandle && f.ProductFamily.ArchivedAt is null);
        }
        if (await Exists()) return;
        try
        {
            await Call(t => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = brandName, Handle = familyHandle }
                }
            }, NoRetry, t), true, ct);
        }
        catch (BillingException b) when (b.OutcomeUnknown || b.Refused)
        {
            // settle: the family may exist already (lost answer, or handle taken)
            if (await Exists()) return;
            throw;
        }
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        var currency = req.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency)) throw new BillingException(400, "currency is required.");
        if (req.Price is null || req.Price < 0) throw new BillingException(400, "price must be zero or more.");
        if (req.Price != decimal.Truncate(req.Price.Value))
            throw new BillingException(400, "price must be a whole number of currency units.");

        var (plans, _) = await PlansWithPricePointAsync(ct);
        var plan = plans.FirstOrDefault(p => p.Plan.Id == planId);
        if (plan.Plan == null) throw new BillingException(404, $"Plan {planId} does not exist.");
        var pricePointId = plan.PricePointId ?? throw new BillingException(409, "The plan has no default price point.");

        var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), false, ct)).Site;
        if (currency == site.Currency)
            throw new BillingException(422, $"{currency} is the shop's primary currency; the plan price is already in it.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(currency))
            throw new BillingException(422, $"{currency} is not a currency enabled on the billing site.");

        _db.CurrencyPriceClaims.Add(new CurrencyPriceClaim { PlanId = planId, Currency = currency });
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            throw new BillingException(409, $"Plan {planId} already has a {currency} price.");
        }

        try
        {
            var body = new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new[]
                    {
                        new CreateProductCurrencyPrice { Currency = currency, Price = (int)req.Price.Value, Role = CurrencyPriceRole.Baseline }
                    }
                }
            };
            try { await Call(t => _client.ProductPricePoints.CreateProductCurrencyPrices(body, NoRetry, t), true, ct); }
            catch (BillingException b) when (b.OutcomeUnknown)
            {
                var read = await Call(t => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true
                }, cancellationToken: t), false, CancellationToken.None);
                if (!(read.PricePoint?.CurrencyPrices?.Any(c => c.Currency == currency) ?? false))
                    throw new BillingException(504, "The outcome of the currency price is unknown; read the plan before retrying.", true);
            }
        }
        catch (BillingException b) when (!b.OutcomeUnknown)
        {
            var c = await _db.CurrencyPriceClaims.FindAsync(planId, currency);
            if (c != null) { _db.CurrencyPriceClaims.Remove(c); await _db.SaveChangesAsync(CancellationToken.None); }
            throw;
        }
        return new CurrencyPriceDto(planId, currency, req.Price.Value);
    }
}
