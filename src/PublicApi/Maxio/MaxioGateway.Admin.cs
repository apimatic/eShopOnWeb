using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed partial class MaxioGateway
{
    private static string Slug(string s)
    {
        var chars = s.Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray();
        var slug = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "plan" : slug;
    }

    public Task<PlanDto> CreatePlan(string name, decimal monthlyPrice, int brandId, string brandName, CancellationToken ct) => Run(async c =>
    {
        var cents = (long)decimal.Round(monthlyPrice * 100, 0, MidpointRounding.AwayFromZero);
        var familyHandle = $"brand-{brandId}";
        var family = await _converge.Once("family:" + familyHandle,
            async f => (await _client.ProductFamilies.ListProductFamilies(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: f))
                .Select(x => x.ProductFamily).FirstOrDefault(x => x?.Handle == familyHandle),
            async f => (await _client.ProductFamilies.CreateProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
            { Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = familyHandle } } }, cancellationToken: f)).ProductFamily
                ?? throw new BillingException(502, "No product family returned."), c);
        var handle = $"{familyHandle}-{Slug(name)}";
        var product = await _converge.Once("plan:" + handle,
            async f =>
            {
                Product? p;
                try { p = (await _client.Products.ReadProductByHandle(new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: f)).Product; }
                catch (ApiException<RawError> ex) when (IsNotFound(ex)) { return null; }
                if (p is null) return null;
                if (p.PriceInCents != cents || p.ProductFamily?.Handle != familyHandle)
                    throw new BillingException(409, $"A plan named '{name}' already exists for this brand with a different price.");
                return p;
            },
            async f => (await _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
            {
                ProductFamilyId = family.Id?.ToString(CultureInfo.InvariantCulture) ?? $"handle:{familyHandle}",
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name, Description = name, Handle = handle, PriceInCents = cents, Interval = 1,
                        IntervalUnit = IntervalUnit.Month, RequireCreditCard = false,
                    },
                },
            }, cancellationToken: f)).Product ?? throw new BillingException(502, "No product returned."), c);
        return ToPlan(product);
    }, ct, write: true);

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string currency, decimal price, CancellationToken ct) => Run(async c =>
    {
        currency = currency.Trim().ToUpperInvariant();
        Product product;
        try { product = (await _client.Products.ReadProduct(new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: c)).Product ?? throw new BillingException(404, "Plan not found."); }
        catch (ApiException<RawError> ex) when (IsNotFound(ex)) { throw new BillingException(404, "Plan not found."); }
        if (product.ArchivedAt is not null) throw new BillingException(409, "The plan is archived.");
        var site = (await _client.Sites.ReadSite(cancellationToken: c)).Site;
        if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"'{currency}' is the site's primary currency; the plan's own price is already in it.");
        // When the site lists its additional currencies, hold the request to them; otherwise Maxio decides.
        if (site?.NonPrimaryCurrencies is { Count: > 0 } known && !known.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"Currency '{currency}' is not configured on the billing site (available: {string.Join(", ", known)}).");
        var pp = product.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point.");
        async Task<ProductPricePoint> ReadPp(CancellationToken f) => (await _client.ProductPricePoints.ReadProductPricePoint(new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
        { ProductId = ProductIdModel.Int(planId), PricePointId = PricePointIdModel.Int(pp), CurrencyPrices = true }, cancellationToken: f)).PricePoint
            ?? throw new BillingException(502, "No price point returned.");
        var point = await ReadPp(c);
        if (point.Type == PricePointType.Custom) throw new BillingException(422, "A custom price point cannot be priced in another currency.");
        if (point.TrialPriceInCents is > 0 || point.InitialChargeInCents is > 0)
            throw new BillingException(422, "Plans with a trial or setup price are not supported for currency pricing.");

        CurrencyPrice? Existing(ProductPricePoint p) => p.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase) && x.Role == CurrencyPriceRole.Baseline);
        bool Matches(CurrencyPrice? e) => e?.Price is { } v && Math.Abs((decimal)v - price) < 0.005m;

        await _converge.Once($"currency:{pp}:{currency}",
            async f => Existing(await ReadPp(f)) is { } e && Matches(e) ? e : null,
            async f =>
            {
                var cur = Existing(await ReadPp(f));
                if (cur?.Id is { } cid)
                    await _client.ProductPricePoints.UpdateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    { ProductPricePointId = pp, Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = cid, Price = (double)price }] } }, cancellationToken: f);
                else
                {
                    var made = await _client.ProductPricePoints.CreateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    { ProductPricePointId = pp, Body = new CreateProductCurrencyPricesRequest { CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Round(price, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }] } }, cancellationToken: f);
                    if (price != Math.Round(price) && made.CurrencyPrices?.FirstOrDefault(x => x.Currency == currency)?.Id is { } nid)
                        await _client.ProductPricePoints.UpdateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        { ProductPricePointId = pp, Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = nid, Price = (double)price }] } }, cancellationToken: f);
                }
                return Existing(await ReadPp(f)) ?? throw new BillingException(502, "The currency price was not found after writing it.");
            }, c);
        var final = Existing(await ReadPp(c));
        if (final?.Price is not { } fv || !Matches(final))
            throw new BillingException(502, $"Maxio holds {final?.Price} for {currency} instead of the requested {price}.");
        return new CurrencyPriceDto(planId, currency, fv, final.FormattedPrice);
    }, ct, write: true);

    public Task<BillingDateDto> SetNextBillingDate(int id, DateOnly date, CancellationToken ct) => Run(async c =>
    {
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow)) throw new BillingException(422, "The next billing date must be in the future.");
        Subscription sub;
        try { sub = await Reload(id, c); }
        catch (ApiException<RawError> ex) when (IsNotFound(ex)) { throw new BillingException(404, "Subscription not found."); }
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure))
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} is not being billed; its next billing date cannot be set.");
        bool Done(Subscription s) => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == date;
        if (!Done(sub))
        {
            var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            try
            {
                await _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                { SubscriptionId = id, Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } } }, cancellationToken: c);
            }
            catch (SdkConnectionException)
            {
                if (!Done(await Reload(id, c))) throw;
            }
            sub = await Reload(id, c);
            if (!Done(sub))
                throw new BillingException(502, $"Maxio accepted the change but the subscription's period now ends {sub.CurrentPeriodEndsAt:O}, not on {date:yyyy-MM-dd}.");
        }
        return new BillingDateDto(id, date.ToString("yyyy-MM-dd"), sub.CurrentPeriodEndsAt, sub.NextAssessmentAt);
    }, ct, write: true);
}
