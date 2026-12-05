using System;
using System.Linq;
using System.Globalization;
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

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record CurrencyPriceDto(int PlanId, string Currency, double? Price);

public partial class MaxioBillingService
{
    public async Task<PlanDto> CreatePlan(string? name, decimal? price, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (price == null || price < 0 || decimal.Round(price.Value, 2) != price.Value)
            throw new BillingException(400, "The monthly price must be a non-negative amount with at most two decimals.");
        if (brandId == null) throw new BillingException(400, "A brand is required.");
        var brand = await _brands.GetByIdAsync(brandId.Value);
        if (brand == null) throw new BillingException(400, $"Brand {brandId} is not a brand in the catalog.");

        var slug = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");
        var handle = $"{slug}-b{brandId}";
        var cents = (long)decimal.Round(price.Value * 100m);
        var familyHandle = $"brand-{brandId}";

        // the brand's own product family holds its plans (and the metered components that go with them)
        await Read(async t =>
        {
            var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), null, t);
            var found = families.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.Handle == familyHandle && f.ArchivedAt == null);
            if (found != null) return new Box<bool>(true);
            await Run<ProductFamilyResponse, CreateProductFamilyError>(
                tt => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle } },
                }, NoRetry, tt),
                e => e.TryGetErrorListResponse1(out var b) ? ListReason(b) : null, t, write: true);
            return new Box<bool>(true);
        }, ct);

        var key = $"plan:{handle}";
        if (!await TryClaim(key)) throw new BillingException(409, $"A plan named '{name.Trim()}' already exists for this brand.");
        try
        {
            var r = await Run<ProductResponse, CreateProductError>(
                t => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = $"handle:{familyHandle}",
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = name.Trim(),
                            AccountingCode = $"brand:{brandId}",
                            RequireCreditCard = false,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        },
                    },
                }, NoRetry, t),
                e => e.TryGetErrorListResponse1(out var b) ? ListReason(b) : null, ct, write: true,
                settle: async t =>
                {
                    try { return await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, null, t); }
                    catch (ApiException) { return null; }
                });
            var p = r.Product;
            await SetClaim(key, (p.Id ?? 0).ToString(CultureInfo.InvariantCulture), "Done");
            return new PlanDto(p.Id ?? 0, p.Handle, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value, brandId);
        }
        catch (BillingException ex)
        {
            if (ex.Status != 504) await ReleaseClaim(key);
            throw;
        }
    }

    public async Task<CurrencyPriceDto> CreateCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "A three-letter currency code is required.");
        if (price == null || price <= 0) throw new BillingException(400, "The price must be greater than zero.");
        var code = currency.Trim().ToUpperInvariant();

        return await Read(async t =>
        {
            var site = (await _client.Sites.ReadSite(null, t)).Site;
            if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(400, $"{code} is the shop's primary currency; the plan is already priced in it.");
            var product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, null, t)).Product;
            if (product.ArchivedAt != null) throw new BillingException(404, "Plan not found.");
            var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");
            var pp = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, null, t)).PricePoint;
            var current = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            CurrencyPricesResponse response;
            if (current?.Id != null)
            {
                response = await Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                    tt => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = current.Id.Value, Price = (double)price.Value }],
                        },
                    }, NoRetry, tt),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? Json(b) : null, t, write: true);
            }
            else
            {
                if (decimal.Truncate(price.Value) != price.Value)
                    throw new BillingException(400, "The price must be a whole amount in that currency.");
                response = await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    tt => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }],
                        },
                    }, NoRetry, tt),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? Json(b) : null, t, write: true);
            }
            var saved = response.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto(planId, code, saved?.Price);
        }, ct);
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly date, CancellationToken ct)
    {
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "The next billing date must be in the future.");
        var sub = await Reread(id, ct);
        if (!(Is(sub.State, SubscriptionState.Active) || Is(sub.State, SubscriptionState.Trialing)))
            throw new BillingException(409, "Only an active or trialing subscription can be given a next billing date.");

        var instant = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        await Run<SubscriptionResponse, UpdateSubscriptionError>(
            t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = instant } },
            }, NoRetry, t),
            e => e.TryGetErrorListResponse1(out var b) ? ListReason(b) : null, ct, write: true,
            settle: async t =>
            {
                var s = await Reread(id, t);
                return s.CurrentPeriodEndsAt is { } at && DateOnly.FromDateTime(at.DateTime) == date ? new SubscriptionResponse { Subscription = s } : null;
            });
        var after = await Reread(id, ct);
        if (after.CurrentPeriodEndsAt is not { } end || DateOnly.FromDateTime(end.DateTime) != date)
            throw new BillingException(502, "The billing system did not apply the requested next billing date.");
        return await Describe(after, ct);
    }
}
