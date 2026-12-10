using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;
using MaxioProduct = MaxioAdvancedBilling.Models.Product;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public partial class MaxioBillingService
{
    // ---------------------------------------------------------------- 8. new plan (staff)

    public async Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");
        var cents = ToCents(request.MonthlyPrice);

        using var cts = Bound(ct, write: true);
        var token = cts.Token;

        var all = await _brands.ListAsync(token);
        var brand = all.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null)
            throw new BillingException(422, $"Unknown brand '{request.Brand}'. Brands in the catalog: {string.Join(", ", all.Select(b => b.Brand))}.");

        // a brand is a Maxio product family: products carry no brand field
        var familyHandle = BrandFamilyPrefix + brand.Id.ToString(CultureInfo.InvariantCulture);
        await _converge.Once($"family:{familyHandle}",
            async c => (await CallRaw(() => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c)))
                .Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle),
            async c => (await Call<ProductFamilyResponse, CreateProductFamilyError>(() => _maxio.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle } },
                }, cancellationToken: c))).ProductFamily
                ?? throw new BillingException(502, "Billing provider returned no product family."), token);

        var handle = Slug($"{brand.Brand}-{request.Name}");
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        var product = await _converge.Once($"plan:{handle}",
            async c => await FindProduct(handle, c),
            async c => (await Call<ProductResponse, CreateProductError>(() => _maxio.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = "handle:" + familyHandle,
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = request.Name.Trim(),
                        Handle = handle,
                        Description = request.Name.Trim(),
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                    },
                },
            }, cancellationToken: c))).Product
                ?? throw new BillingException(502, "Billing provider returned no product."), token);

        // the same handle with other terms is another plan: a name clash
        if (product.PriceInCents != cents || product.ProductFamily?.Handle != familyHandle)
            throw new BillingException(409, $"A plan named '{request.Name}' already exists for brand '{brand.Brand}' with different terms.");

        _log.LogInformation("Plan {Handle} ready (id {Id})", product.Handle, product.Id);
        return ToPlan(product, brand.Brand);
    }

    private async Task<MaxioProduct?> FindProduct(string handle, CancellationToken ct)
    {
        try
        {
            return (await CallRaw(() => _maxio.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct))).Product;
        }
        catch (BillingException ex) when (IsStatus(ex, 404)) { return null; }
    }

    private static long ToCents(decimal price)
    {
        if (price <= 0) throw new BillingException(400, "price must be greater than zero.");
        var cents = price * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, "price can have at most two decimals.");
        return (long)cents;
    }

    // ---------------------------------------------------------------- 9. currency price (staff)

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Currency)) throw new BillingException(400, "currency is required.");
        var currency = request.Currency.Trim().ToUpperInvariant();
        var minor = ToCents(request.Price);

        using var cts = Bound(ct, write: true);
        var token = cts.Token;

        // the plan must be one this app offers
        MaxioProduct product;
        try
        {
            product = (await CallRaw(() => _maxio.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: token))).Product
                ?? throw new BillingException(404, "Plan not found.");
        }
        catch (BillingException ex) when (IsStatus(ex, 404)) { throw new BillingException(404, "Plan not found.", ex); }
        var brands = await BrandNames(token);
        if (product.ArchivedAt is not null || BrandIdOf(product) is not { } bid || !brands.ContainsKey(bid))
            throw new BillingException(404, "Plan not found.");

        // the currency must be one the site defines
        var site = (await CallRaw(() => _maxio.Sites.ReadSite(cancellationToken: token))).Site;
        if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is already the site's primary currency; the plan's own price applies.");
        // Whether the currency is enabled on the site is Maxio's call: its refusal is returned as the reason.

        var ppId = product.DefaultProductPricePointId ?? throw new BillingException(502, "Plan has no price point.");

        async Task<ProductPricePoint> ReadPoint(CancellationToken c) =>
            (await CallRaw(() => _maxio.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = ppId,
                CurrencyPrices = true,
            }, cancellationToken: c))).PricePoint ?? throw new BillingException(502, "Billing provider returned no price point.");

        CurrencyPrice? Existing(ProductPricePoint pp) => pp.CurrencyPrices?
            .FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase) && p.Role == CurrencyPriceRole.Baseline);

        async Task Write(CancellationToken c)
        {
            var current = Existing(await ReadPoint(c));
            if (current is null)
            {
                // create takes a whole number; the exact price is set by the update below
                await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _maxio.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Round(PriceUnits(minor), MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }],
                        },
                    }, cancellationToken: c));
                current = Existing(await ReadPoint(c));
            }
            if (current?.Id is { } cpId && !Matches(current, minor))
            {
                await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(
                    new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = cpId, Price = PriceUnits(minor) }],
                        },
                    }, cancellationToken: c));
            }
        }

        try { await Write(token); }
        catch (BillingException ex) when (Unsettled(ex))
        {
            var landed = Existing(await ReadPoint(token));
            if (landed is null || !Matches(landed, minor)) throw;
        }

        var final = Existing(await ReadPoint(token)) ?? throw new BillingException(502, "Billing provider did not keep the currency price.");
        return new CurrencyPriceDto
        {
            PlanId = planId,
            Currency = currency,
            Price = request.Price,
            FormattedPrice = final.FormattedPrice,
        };
    }

    // Unit sent to Maxio is checked against the sandbox (see the integration tests).
    private static double PriceUnits(long minor) => minor / 100d;
    private static bool Matches(CurrencyPrice p, long minor) => p.Price is { } v && Math.Abs(v - PriceUnits(minor)) < 0.005;

    // ---------------------------------------------------------------- 10. next billing date (staff)

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a calendar date formatted YYYY-MM-DD.");

        using var cts = Bound(ct, write: true);
        var token = cts.Token;
        var sub = await ReadSub(id, token);

        if (!Live(sub) && !Is(sub, SubscriptionState.PastDue, SubscriptionState.SoftFailure))
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} has no next billing date to set.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);   // noon on the site's clock
        if (target <= DateTimeOffset.UtcNow) throw new BillingException(400, "date must be in the future.");

        bool Landed(MaxioSubscription s) => s.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.DateTime) == day;
        if (Landed(sub)) return ToDto(sub);

        try
        {
            await Call<SubscriptionResponse, UpdateSubscriptionError>(() => _maxio.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
                }, cancellationToken: token));
        }
        catch (BillingException ex) when (Unsettled(ex))
        {
            var after = await ReadSub(id, token);
            if (Landed(after)) return ToDto(after);
            throw;
        }

        var confirmed = await ReadSub(id, token);
        if (!Landed(confirmed))
            throw new BillingException(502, "Billing provider did not apply the requested next billing date.");
        _log.LogInformation("Subscription {SubscriptionId} next billing date set to {Date}", id, date);
        return ToDto(confirmed);
    }
}
