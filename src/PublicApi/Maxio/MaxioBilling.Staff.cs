using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public partial class MaxioBilling
{
    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > 60 ? s[..60].Trim('-') : s;
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal monthlyPrice, int brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioException(400, "name is required.");
        if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
            throw new MaxioException(422, "monthlyPrice must be greater than 0 with at most 2 decimals.");
        var brand = await _brands.GetByIdAsync(brandId);
        if (brand == null) throw new MaxioException(422, $"Brand {brandId} is not one of the shop's catalog brands.");
        var slug = Slug(name);
        if (slug.Length == 0) throw new MaxioException(422, "name must contain letters or digits.");
        var handle = $"b{brandId}-{slug}";

        var key = $"plan:{handle}";
        if (!await _claims.TryClaimAsync(key))
            throw new MaxioException(409, "A plan with this name is already being created for this brand.");
        try
        {
            await EnsureFamily(ct);
            var cents = (long)Math.Round(monthlyPrice * 100m, MidpointRounding.AwayFromZero);
            ProductResponse created;
            try
            {
                created = await Write(
                    () => _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = "handle:" + FamilyHandle,
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Description = name.Trim(),
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                Handle = handle,
                                RequireCreditCard = false,
                            }
                        }
                    }, cancellationToken: ct),
                    async () =>
                    {
                        try { return await Call(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)); }
                        catch (MaxioException ex) when (ex.StatusCode == 404) { return null; }
                    });
            }
            catch (MaxioException ex) when (ex.StatusCode == 422)
            {
                throw new MaxioException(409, $"The plan could not be created (a plan named '{name.Trim()}' may already exist for this brand): {ex.Message}", ex);
            }
            var p = created.Product ?? throw new MaxioException(502, "The billing system did not return the plan.");
            return ToPlan(p, brandId, new Dictionary<int, string> { [brandId] = brand.Brand }, null);
        }
        finally
        {
            await _claims.ReleaseAsync(key);
        }
    }

    private async Task EnsureFamily(CancellationToken ct)
    {
        async Task<bool> Exists() =>
            (await Call(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct)))
                .Any(f => f.ProductFamily?.Handle == FamilyHandle);

        if (await Exists()) return;
        try
        {
            await Write(
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = "eShop plans", Handle = FamilyHandle } }
                }, cancellationToken: ct),
                async () => await Exists() ? new ProductFamilyResponse() : null);
        }
        catch (MaxioException ex) when (ex.StatusCode == 422)
        {
            // a racing caller may have created it first: reuse it, otherwise surface the refusal
            if (!await Exists()) throw;
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal price, CancellationToken ct)
    {
        if (planId <= 0) throw new MaxioException(400, "planId must be positive.");
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new MaxioException(400, "currency must be a 3-letter ISO 4217 code.");
        if (price <= 0 || decimal.Round(price, 2) != price)
            throw new MaxioException(422, "price must be greater than 0 with at most 2 decimals.");
        var cur = currency.Trim().ToUpperInvariant();

        var (plan, _) = await ResolveOfferedPlan(null, planId, ct);
        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (string.Equals(site?.Currency, cur, StringComparison.OrdinalIgnoreCase))
            throw new MaxioException(422, $"{cur} is the shop's primary currency; price it in another currency.");
        IReadOnlyList<string> enabled = site?.NonPrimaryCurrencies ?? new List<string>();
        if (!enabled.Contains(cur, StringComparer.OrdinalIgnoreCase))
            throw new MaxioException(422, $"Currency {cur} is not enabled on the billing site (enabled: {(enabled.Count == 0 ? "none" : string.Join(", ", enabled))}).");
        if (plan.DefaultProductPricePointId == null)
            throw new MaxioException(502, "The plan has no default price point.");

        var key = $"ccy:{planId}:{cur}";
        if (!await _claims.TryClaimAsync(key))
            throw new MaxioException(409, "A price change for this plan and currency is already in progress.");
        try
        {
            var pointId = plan.DefaultProductPricePointId.Value;
            async Task<ProductPricePoint?> Point() =>
                (await Call(() => _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
                {
                    ProductId = ProductIdModel.Int(planId),
                    CurrencyPrices = true,
                    PerPage = PerPage,
                }, cancellationToken: ct))).PricePoints?.FirstOrDefault(p => p.Id == pointId);

            var point = await Point() ?? throw new MaxioException(502, "The plan's price point could not be read.");
            var existing = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase) && c.Role?.Value == "baseline");

            async Task<CurrencyPricesResponse?> Settled()
            {
                var p = await Point();
                var hit = p?.CurrencyPrices?.Where(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase)).ToList();
                return hit is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = hit } : null;
            }

            CurrencyPricesResponse r;
            if (existing?.Id != null)
            {
                r = await Write(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = CurrencyPriceUnits(price) } } },
                }, cancellationToken: ct), Settled);
            }
            else
            {
                // the create request's price member is an int in this SDK: only whole currency units can be sent
                if (price != decimal.Truncate(price))
                    throw new MaxioException(422, "A new currency price must be a whole number of currency units.");
                var prices = new List<CreateProductCurrencyPrice>
                {
                    new() { Currency = cur, Price = (int)CurrencyPriceUnits(price), Role = CurrencyPriceRole.Baseline }
                };
                r = await Write(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pointId,
                    Body = new CreateProductCurrencyPricesRequest { CurrencyPrices = prices },
                }, cancellationToken: ct), Settled);
            }
            var set = r.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto
            {
                PlanId = planId,
                PlanHandle = plan.Handle ?? string.Empty,
                Currency = cur,
                Price = price,
                FormattedPrice = set?.FormattedPrice,
            };
        }
        finally
        {
            await _claims.ReleaseAsync(key);
        }
    }

    /// <summary>Currency prices are sent in whole/decimal currency units (the sandbox has no extra currency enabled, so this could not be read back).</summary>
    private static double CurrencyPriceUnits(decimal price) => (double)price;

    public async Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly date, CancellationToken ct)
    {
        if (id <= 0) throw new MaxioException(400, "subscriptionId must be positive.");
        if (date < DateOnly.FromDateTime(DateTime.UtcNow)) throw new MaxioException(422, "The next billing date must not be in the past.");
        Subscription s;
        try { s = await ReadSub(id, ct); }
        catch (MaxioException ex) when (ex.StatusCode == 404) { throw new MaxioException(404, "Subscription not found.", ex); }
        var st = State(s);
        if (st is not ("active" or "trialing"))
            throw new MaxioException(409, $"The subscription is '{st}'; its next billing date cannot be set.");

        async Task<Subscription> Apply(TimeSpan offset)
        {
            var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
            await Write(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                }, cancellationToken: ct),
                async () => await TryReadSub(id, ct) is { } x && LocalDate(x) == date ? new SubscriptionResponse { Subscription = x } : null);
            return await ReadSub(id, ct);
        }

        var after = await Apply(TimeSpan.Zero);
        if (LocalDate(after) is { } got && got != date && after.CurrentPeriodEndsAt is { } ends)
            after = await Apply(ends.Offset); // the site's time zone shifted the date: resend once in the zone Maxio reports
        if (LocalDate(after) != date)
            throw new MaxioException(502, "The billing system did not apply the requested billing date.");
        return ToDto(after);
    }

    private static DateOnly? LocalDate(Subscription s) =>
        s.CurrentPeriodEndsAt is { } d ? DateOnly.FromDateTime(d.DateTime) : null;
}
