using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public partial class MaxioBillingService
{
    // ---------------------------------------------------------------- new plans

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct) => Run(async t =>
    {
        if (string.IsNullOrWhiteSpace(name) || monthlyPrice == null || monthlyPrice <= 0 || string.IsNullOrWhiteSpace(brand))
        {
            throw new BillingException(400, "name, a positive monthlyPrice and brand are required.");
        }

        var catalogBrand = await FindBrand(brand, t)
            ?? throw new BillingException(422, $"'{brand}' is not a brand in the shop's catalog.");

        var handle = Slug($"{catalogBrand.Brand}-{name}");
        var family = await EnsureFamily(catalogBrand, t);

        return await WithClaim($"plan:{handle}", async () =>
        {
            if (await ProductByHandle(handle, t) != null)
            {
                throw new BillingException(409, $"A plan with handle '{handle}' already exists.");
            }

            try
            {
                var created = await Call<ProductResponse, CreateProductError>(
                    () => _client.Products.CreateProduct(
                        new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                        {
                            ProductFamilyId = family.ToString(CultureInfo.InvariantCulture),
                            Body = new CreateOrUpdateProductRequest
                            {
                                Product = new CreateOrUpdateProduct
                                {
                                    Name = name.Trim(),
                                    Description = $"{name.Trim()} ({catalogBrand.Brand})",
                                    PriceInCents = (long)Math.Round(monthlyPrice.Value * 100m, MidpointRounding.AwayFromZero),
                                    Interval = 1,
                                    IntervalUnit = IntervalUnit.Month,
                                    Handle = handle,
                                    RequireCreditCard = false,
                                },
                            },
                        }, cancellationToken: t),
                    e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : ErrBody(e));
                return ToPlan(created.Product);
            }
            catch (UnknownOutcomeException ex)
            {
                var found = await ProductByHandle(handle, t);
                return found != null ? ToPlan(found) : throw new UnknownOutcomeException(ex);
            }
        });
    }, ct);

    private async Task<Product?> ProductByHandle(string handle, CancellationToken ct)
    {
        try
        {
            return (await Call(() => _client.Products.ReadProductByHandle(
                new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct))).Product;
        }
        catch (BillingException b) when (b.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<CatalogBrand?> FindBrand(string brand, CancellationToken ct)
    {
        var all = await _brands.ListAsync(ct);
        return int.TryParse(brand, out var id)
            ? all.FirstOrDefault(b => b.Id == id)
            : all.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private async Task<int> EnsureFamily(CatalogBrand brand, CancellationToken ct)
    {
        async Task<int?> Look()
        {
            var list = await Call(() => _client.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return list.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f != null && f.ArchivedAt == null && string.Equals(f.Name, brand.Brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var existing = await Look();
        if (existing != null)
        {
            return existing.Value;
        }

        return await WithClaim($"fam:{brand.Id}", async () =>
        {
            var again = await Look();
            if (again != null)
            {
                return again.Value;
            }

            try
            {
                var created = await Call<ProductFamilyResponse, CreateProductFamilyError>(
                    () => _client.ProductFamilies.CreateProductFamily(
                        new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand } },
                        }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : ErrBody(e));
                return created.ProductFamily!.Id!.Value;
            }
            catch (UnknownOutcomeException ex)
            {
                return await Look() ?? throw new UnknownOutcomeException(ex);
            }
        });
    }

    private static string Slug(string value) =>
        Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    // ---------------------------------------------------------------- currency prices

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Run(async t =>
    {
        if (string.IsNullOrWhiteSpace(currency) || price == null || price <= 0)
        {
            throw new BillingException(400, "currency and a positive price are required.");
        }

        currency = currency.Trim().ToUpperInvariant();
        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: t))).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(422, $"{currency} is the shop's main currency; its price is the plan's own price.");
        }

        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
        {
            throw new BillingException(422, $"{currency} is not a currency this billing site is set up to charge in.");
        }

        Product product;
        try
        {
            product = (await Call(() => _client.Products.ReadProduct(
                new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t))).Product;
        }
        catch (BillingException b) when (b.StatusCode == 404)
        {
            throw new BillingException(404, "There is no such plan.", b);
        }

        if (product.ArchivedAt != null || product.DefaultProductPricePointId == null)
        {
            throw new BillingException(409, "This plan is archived or has no price point to price.");
        }

        var pricePointId = product.DefaultProductPricePointId.Value;
        var pp = await ReadPricePoint(planId, pricePointId, t);
        if ((pp.TrialPriceInCents ?? 0) > 0 || (pp.InitialChargeInCents ?? 0) > 0)
        {
            throw new BillingException(422, "This plan has a trial or setup price, which this endpoint cannot price in another currency.");
        }

        return await WithClaim($"ccy:{planId}:{currency}", async () =>
        {
            var existing = pp.CurrencyPrices?.FirstOrDefault(c =>
                string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
            try
            {
                if (existing?.Id != null)
                {
                    await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                            new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new UpdateCurrencyPricesRequest
                                {
                                    CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price.Value } },
                                },
                            }, cancellationToken: t),
                        ErrBody);
                }
                else
                {
                    await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                            new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new CreateProductCurrencyPricesRequest
                                {
                                    CurrencyPrices = new[]
                                    {
                                        new CreateProductCurrencyPrice
                                        {
                                            Currency = currency,
                                            Price = (int)Math.Round(price.Value, MidpointRounding.AwayFromZero),
                                            Role = CurrencyPriceRole.Baseline,
                                        },
                                    },
                                },
                            }, cancellationToken: t),
                        ErrBody);
                }
            }
            catch (UnknownOutcomeException)
            {
                // settled by the read below
            }

            var after = (await ReadPricePoint(planId, pricePointId, t)).CurrencyPrices?
                .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
            if (after?.Id != null && after.Price != null && (decimal)after.Price.Value != price.Value)
            {
                // create takes whole units only: set the exact amount (cents included) with an update
                await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = after.Id.Value, Price = (double)price.Value } },
                            },
                        }, cancellationToken: t),
                    ErrBody);
                after = (await ReadPricePoint(planId, pricePointId, t)).CurrencyPrices?
                    .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
            }

            if (after?.Price == null || (decimal)after.Price.Value != price.Value)
            {
                throw new BillingException(502, $"Maxio did not store the requested {currency} price (it holds {after?.FormattedPrice ?? "none"}).");
            }

            return new CurrencyPriceDto(planId, currency, (decimal)after.Price.Value, after.FormattedPrice);
        });
    }, ct);

    private async Task<ProductPricePoint> ReadPricePoint(int planId, int pricePointId, CancellationToken ct) =>
        (await Call(() => _client.ProductPricePoints.ReadProductPricePoint(
            new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true,
            }, cancellationToken: ct))).PricePoint;

    // ---------------------------------------------------------------- next billing date

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct) => Run(async t =>
    {
        var sub = await ReadSubOr404(id, t);
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue))
        {
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} is not billed again, so it has no next billing date to set.");
        }

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero; // Maxio reports times in the site's time zone
        DateTimeOffset when;
        if (DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            when = new DateTimeOffset(day.AddHours(12), offset); // a date alone means noon in the site's time zone
        }
        else if (date == null || !date.Contains('T') || !DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out when))
        {
            throw new BillingException(400, "date is required and must be YYYY-MM-DD or a full timestamp with an offset.");
        }

        if (when <= DateTimeOffset.UtcNow)
        {
            throw new BillingException(400, "The next billing date must be in the future.");
        }

        return await WriteSub(id, "nbd",
            () => Call<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
                    }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : ErrBody(e)),
            s => s.CurrentPeriodEndsAt != null && s.CurrentPeriodEndsAt.Value.ToUniversalTime().Date == when.ToUniversalTime().Date, t);
    }, ct);
}
