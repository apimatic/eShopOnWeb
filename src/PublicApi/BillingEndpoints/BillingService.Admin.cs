using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using MaxSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

// Staff operations: plans, currency prices, next billing date.
public partial class BillingService
{
    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    public async Task<IResult> CreatePlan(CreatePlanRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.Price is null || req.Price <= 0 || decimal.Round(req.Price.Value, 2) != req.Price.Value)
            throw new BillingException(400, "price must be a positive monthly amount with at most 2 decimals.");
        if (req.BrandId is null && string.IsNullOrWhiteSpace(req.Brand)) throw new BillingException(400, "brand is required.");

        // The brand must be one of the shop's catalog brands.
        var brands = await _brands.ListAsync(ct);
        var brand = req.BrandId is int bid
            ? brands.FirstOrDefault(b => b.Id == bid)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, req.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null) throw new BillingException(422, "The brand is not one of the shop's catalog brands.");

        var familyHandle = "brand-" + brand.Id;
        var familyId = await FindFamilyId(familyHandle, ct);
        if (familyId is null)
        {
            var fam = await Write<ProductFamilyResponse, CreateProductFamilyError>("family", brand.Id.ToString(),
                t => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle } },
                }, NoRetry, t),
                async t =>
                {
                    var id = await FindFamilyId(familyHandle, t);
                    return id is null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id, Handle = familyHandle, Name = brand.Brand } };
                }, ct,
                e => e.TryGetErrorListResponse1(out var v) ? ListReason(v) : null);
            familyId = fam.ProductFamily.Id ?? throw new BillingException(502, "Maxio returned no product family id.");
        }

        var handle = Slug(req.Name);
        try
        {
            await Call<ProductResponse, RawError>(t => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct);
            throw new BillingException(409, "A plan with handle '" + handle + "' already exists.");
        }
        catch (BillingException ex) when (ex.Status == 404) { /* free */ }

        var created = await Write<ProductResponse, CreateProductError>("plan", brand.Id + "|" + handle,
            t => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.Value.ToString(),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = req.Name.Trim(),
                        Description = req.Name.Trim(),
                        PriceInCents = (long)decimal.Round(req.Price.Value * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle,
                        RequireCreditCard = false,
                    },
                },
            }, NoRetry, t),
            async t =>
            {
                try { return await Call<ProductResponse, RawError>(x => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: x), t); }
                catch (BillingException ex) when (ex.Status == 404) { return null; }
            }, ct,
            e => e.TryGetErrorListResponse1(out var v) ? ListReason(v) : null);
        var dto = ToPlanDto(created.Product) with { BrandId = brand.Id, Brand = brand.Brand };
        return Results.Created($"api/plans/{dto.Id}", dto);
    }

    private async Task<int?> FindFamilyId(string handle, CancellationToken ct)
    {
        var all = await Call<IReadOnlyList<ProductFamilyResponse>, RawError>(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
        return all.Select(f => f.ProductFamily).FirstOrDefault(f => f.ArchivedAt is null && string.Equals(f.Handle, handle, StringComparison.Ordinal))?.Id;
    }

    public async Task<IResult> AddCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        var currency = req.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3) throw new BillingException(400, "currency must be a 3-letter ISO code.");
        if (req.Price is null || req.Price <= 0) throw new BillingException(400, "price must be positive.");
        if (req.Price.Value != decimal.Truncate(req.Price.Value)) throw new BillingException(422, "price must be a whole number of currency units.");

        // The currency must be a site currency other than the primary one.
        var site = await ReadSite(ct);
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, "'" + currency + "' is the site's primary currency; use the plan price instead.");
        var supported = site.NonPrimaryCurrencies ?? new List<string>();
        if (!supported.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, "Currency '" + currency + "' is not enabled at the billing site (enabled: " + (supported.Count == 0 ? "none" : string.Join(", ", supported)) + ").");

        var product = (await Call<ProductResponse, RawError>(t => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t), ct)).Product;
        var ppId = product.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point.");
        Task<ProductPricePointResponse> ReadPp(CancellationToken t) => Call<ProductPricePointResponse, RawError>(x => _client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest { ProductId = planId, PricePointId = ppId, CurrencyPrices = true }, cancellationToken: x), t);
        var pp = (await ReadPp(ct)).PricePoint;
        if (pp.Type == PricePointType.Custom) throw new BillingException(422, "Currency prices cannot be set on a custom price point.");
        var existing = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
        var price = (int)req.Price.Value;

        async Task<CurrencyPricesResponse?> Settle(CancellationToken t)
        {
            var again = (await ReadPp(t)).PricePoint.CurrencyPrices?.Where(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList();
            return again is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = again } : null;
        }

        CurrencyPricesResponse r;
        if (existing?.Id is int cpId)
            r = await Write<CurrencyPricesResponse, UpdateProductCurrencyPricesError>("currency", planId + "|" + currency,
                t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = ppId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = cpId, Price = price } } },
                }, NoRetry, t), Settle, ct, e => e.TryGetErrorArrayMapResponse1(out _) ? "Maxio refused the price." : null);
        else
            r = await Write<CurrencyPricesResponse, CreateProductCurrencyPricesError>("currency", planId + "|" + currency,
                t => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = ppId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = currency, Price = price, Role = CurrencyPriceRole.Baseline } },
                    },
                }, NoRetry, t), Settle, ct, e => e.TryGetErrorArrayMapResponse1(out _) ? "Maxio refused the price." : null);
        var cp = r.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        return Results.Ok(new CurrencyPriceDto(planId, currency, cp?.FormattedPrice, cp?.Price));
    }

    public async Task<IResult> SetNextBillingDate(int id, string? dateText, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        MaxSubscription sub;
        try { sub = await ReadSub(id, ct); }
        catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, "Subscription not found."); }
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, "The next billing date can only be set on an active or trialing subscription (state: " + sub.State?.Value + ").");
        var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var todayInSite = DateTimeOffset.UtcNow.ToOffset(offset).Date;
        if (day.Date <= todayInSite) throw new BillingException(400, "The next billing date must be in the future.");
        var at = new DateTimeOffset(day.Date.AddHours(12), offset);

        var r = await Write<SubscriptionResponse, UpdateSubscriptionError>("nextbilling", id.ToString(),
            t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, NoRetry, t),
            async t => { var s = await ReadSub(id, t); return s.CurrentPeriodEndsAt?.ToOffset(offset).Date == day.Date ? new SubscriptionResponse { Subscription = s } : null; }, ct,
            e => e.TryGetErrorListResponse1(out var v) ? ListReason(v) : null);
        var next = r.Subscription.CurrentPeriodEndsAt?.ToOffset(offset).Date;
        if (next != day.Date) throw new BillingException(502, "Maxio did not confirm the new billing date.");
        return Results.Ok(new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
    }
}
