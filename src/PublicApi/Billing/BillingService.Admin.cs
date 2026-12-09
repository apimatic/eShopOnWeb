using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Staff features.</summary>
public partial class BillingService
{
    public static string Slug(string name) => Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    // ------------------------------------------------------------------ F8 plans

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, CancellationToken ct) =>
        Bounded(ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(name) || Slug(name).Length == 0) throw new BillingException(400, "A plan name is required.");
            if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
                throw new BillingException(400, "The monthly price must be greater than zero with at most two decimals.");
            if (brandId is null) throw new BillingException(400, "A brand is required.");
            var brand = await _brands.GetByIdAsync(brandId.Value, t);
            if (brand is null) throw new BillingException(404, $"Brand {brandId} is not in the catalog.");

            var familyHandle = await EnsureBrandFamily(brand, t);
            var handle = $"{brand.Id}-{Slug(name)}";

            async Task<ProductResponse?> Existing()
            {
                try { return await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t); }
                catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
            }

            return await Claimed($"plan:{handle}", t, keep: false,
                work: async () =>
                {
                    var found = (await RunRaw(Existing))?.Product;
                    if (found is not null) return (ToPlan(found, brand.Id), "exists");
                    try
                    {
                        var created = await Run<ProductResponse, CreateProductError>(
                            () => _client.Products.CreateProduct(new CreateProductRequest
                            {
                                ProductFamilyId = $"handle:{familyHandle}",
                                Body = new CreateOrUpdateProductRequest
                                {
                                    Product = new CreateOrUpdateProduct
                                    {
                                        Name = name.Trim(),
                                        Description = name.Trim(),
                                        Handle = handle,
                                        PriceInCents = (long)(monthlyPrice.Value * 100m),
                                        Interval = 1,
                                        IntervalUnit = IntervalUnit.Month,
                                        RequireCreditCard = false,
                                    },
                                },
                            }, cancellationToken: t),
                            e => e.TryGetErrorListResponse1(out var b) ? b : null,
                            settleUnknown: Existing);
                        var plan = ToPlan(created.Product!, brand.Id);
                        _log.LogInformation("Created plan {Handle}", plan.Handle);
                        return (plan, "created");
                    }
                    catch (BillingException e) when (e.StatusCode == 422)
                    {
                        var again = (await RunRaw(Existing))?.Product; // Maxio already holds it: carry on with it
                        if (again is null) throw;
                        return (ToPlan(again, brand.Id), "exists");
                    }
                },
                fromResult: _ => Task.FromResult<PlanDto>(null!));
        });

    private async Task<string> EnsureBrandFamily(CatalogBrand brand, CancellationToken t)
    {
        var handle = $"{BrandFamilyPrefix}{brand.Id}";
        async Task<bool> Exists() =>
            (await RunRaw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t)))
                .Any(f => f.ProductFamily?.Handle == handle && f.ProductFamily.ArchivedAt is null);

        if (await Exists()) return handle;
        await Claimed($"family:{brand.Id}", t, keep: false,
            work: async () =>
            {
                if (await Exists()) return (handle, "exists");
                try
                {
                    await Run<ProductFamilyResponse, CreateProductFamilyError>(
                        () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest
                            {
                                ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle },
                            },
                        }, cancellationToken: t),
                        e => e.TryGetErrorListResponse1(out var b) ? b : null);
                }
                catch (BillingException e) when (e.StatusCode is 422 or 503)
                {
                    if (!await Exists()) throw; // re-read: the family may exist already, or the write may have landed
                }
                return (handle, "created");
            },
            fromResult: _ => Task.FromResult<string>(null!));
        return handle;
    }

    // ------------------------------------------------------------------ F9 currency price

    private static readonly Regex Iso = new("^[A-Z]{3}$", RegexOptions.Compiled);

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) =>
        Bounded(ct, async t =>
        {
            currency = currency?.Trim().ToUpperInvariant();
            if (currency is null || !Iso.IsMatch(currency)) throw new BillingException(400, "The currency must be a three-letter ISO code.");
            if (price is null || price <= 0) throw new BillingException(400, "The price must be greater than zero.");
            var wanted = price.Value;
            var code = currency;

            ProductResponse product;
            try { product = await RunRaw(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t)); }
            catch (BillingException e) when (IsNotFound(e)) { throw new BillingException(404, "Plan not found."); }
            var p = product.Product;
            var brandId = BrandIdOfFamily(p?.ProductFamily?.Handle);
            if (p is null || p.ArchivedAt is not null || brandId is null || !(await BrandIds(t)).Contains(brandId.Value))
                throw new BillingException(404, "Plan not found.");
            if (p.DefaultProductPricePointId is null) throw new BillingException(502, "The plan has no default price point.");
            var pricePointId = p.DefaultProductPricePointId.Value;

            var site = await RunRaw(() => _client.Sites.ReadSite(cancellationToken: t));
            var configured = site.Site?.NonPrimaryCurrencies ?? new List<string>();
            if (!configured.Contains(code, StringComparer.OrdinalIgnoreCase))
                throw new BillingException(422, $"Currency {code} is not configured on the billing site (configured: {string.Join(", ", configured)}).");

            async Task<CurrencyPrice?> Current() =>
                (await RunRaw(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: t))).PricePoint.CurrencyPrices?
                    .FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));

            Task UpdateExact(int currencyPriceId) =>
                Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = currencyPriceId, Price = (double)wanted } },
                        },
                    }, cancellationToken: t),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? b : null);

            return await Claimed($"currency:{planId}:{code}", t, keep: false,
                work: async () =>
                {
                    var existing = await Current();
                    if (existing?.Id is not null)
                    {
                        await UpdateExact(existing.Id.Value);
                    }
                    else
                    {
                        // The create call takes a whole number; a price with cents is then set exactly by the update.
                        var created = await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                            () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new CreateProductCurrencyPricesRequest
                                {
                                    CurrencyPrices = new List<CreateProductCurrencyPrice>
                                    {
                                        new() { Currency = code, Price = (int)Math.Round(wanted, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline },
                                    },
                                },
                            }, cancellationToken: t),
                            e => e.TryGetErrorArrayMapResponse1(out var b) ? b : null,
                            settleUnknown: async () => await Current() is null ? null : new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() });
                        var id = created.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))?.Id
                                 ?? (await Current())?.Id;
                        if (id is not null && Math.Round(wanted, MidpointRounding.AwayFromZero) != wanted)
                            await UpdateExact(id.Value);
                    }

                    var final = await Current();
                    if (final?.Price is null || (decimal)final.Price.Value != wanted)
                        throw new BillingException(502, $"Maxio stored {final?.Price?.ToString(CultureInfo.InvariantCulture) ?? "no price"} for {code}, not the requested {wanted}.");
                    _log.LogInformation("Plan {Plan} priced in {Currency}", planId, code);
                    return (new CurrencyPriceDto(planId, code, (decimal)final.Price.Value), "done");
                },
                fromResult: _ => Task.FromResult<CurrencyPriceDto>(null!));
        });

    // ------------------------------------------------------------------ F10 next billing date

    public Task<NextBillingDateDto> SetNextBillingDate(int id, string? date, CancellationToken ct) =>
        Bounded(ct, async t =>
        {
            if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "The date must be formatted YYYY-MM-DD.");

            Subscription sub;
            try { sub = await ReadSub(id, t); }
            catch (BillingException e) when (IsNotFound(e)) { throw new BillingException(404, "Subscription not found."); }
            if (BrandIdOfFamily(sub.Product?.ProductFamily?.Handle) is null) throw new BillingException(404, "Subscription not found.");
            if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
                throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' is not billed, so it has no next billing date to set.");

            var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
            var todayAtSite = DateTimeOffset.UtcNow.ToOffset(offset).Date;
            if (day.Date <= todayAtSite) throw new BillingException(400, "The next billing date must be in the future.");

            var wanted = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            // noon at the site's offset: the charge lands on that calendar day whatever the zone
            var at = new DateTimeOffset(day.Date.AddHours(12), offset);

            return await Claimed($"nextbilling:{id}:{wanted}", t, keep: false,
                work: async () =>
                {
                    async Task<SubscriptionResponse?> Settle()
                    {
                        var s = await ReadSub(id, t);
                        return s.CurrentPeriodEndsAt?.Date == day.Date ? new SubscriptionResponse { Subscription = s } : null;
                    }
                    await Run<SubscriptionResponse, UpdateSubscriptionError>(
                        () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                        }, cancellationToken: t),
                        e => e.TryGetErrorListResponse1(out var b) ? b : null, Settle);

                    // The update response carries no next-billing field: read it back to prove the date took.
                    var after = await ReadSub(id, t);
                    if (after.CurrentPeriodEndsAt is null || after.CurrentPeriodEndsAt.Value.Date != day.Date)
                        throw new BillingException(502, $"Maxio did not set the next billing date to {wanted} (it reports {after.CurrentPeriodEndsAt:yyyy-MM-dd}).");
                    _log.LogInformation("Subscription {Id} next billing {Date}", id, wanted);
                    return (new NextBillingDateDto(id, wanted), "done");
                },
                fromResult: _ => Task.FromResult<NextBillingDateDto>(null!));
        });
}
