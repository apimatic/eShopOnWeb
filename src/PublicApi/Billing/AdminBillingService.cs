using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Staff-facing billing operations (administrator role).</summary>
public class AdminBillingService
{
    public const string BrandFamilyPrefix = "eshop-brand-";

    private readonly MaxioGateway _gateway;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;

    public AdminBillingService(MaxioGateway gateway, ClaimStore claims, IReadRepository<CatalogBrand> brands)
    {
        _gateway = gateway;
        _claims = claims;
        _brands = brands;
    }

    // ---- feature 8 -------------------------------------------------------------------------------

    public async Task<PlanDto> CreatePlan(CreatePlanRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new BillingFailure(422, "name is required.");
        if (request.MonthlyPrice is null || request.MonthlyPrice < 0 || request.MonthlyPrice > 10_000_000m)
            throw new BillingFailure(422, "monthlyPrice must be a non-negative amount.");
        if (request.BrandId is null)
            throw new BillingFailure(422, "brandId is required.");

        // The brand must be one of the shop's catalog brands.
        var brand = await _brands.GetByIdAsync(request.BrandId.Value, _gateway.Token);
        if (brand is null)
            throw new BillingFailure(422, $"brandId {request.BrandId} is not a brand in the catalog.");

        var handle = Slug(request.Name);
        if (handle.Length == 0)
            throw new BillingFailure(422, "name must contain letters or digits.");
        var cents = (long)Math.Round(request.MonthlyPrice.Value * 100m, MidpointRounding.AwayFromZero);

        var familyHandle = BrandFamilyPrefix + brand.Id.ToString(CultureInfo.InvariantCulture);
        await EnsureFamily(familyHandle, brand.Brand);

        var claim = await _claims.TryClaim($"plan:{handle}", _gateway.Token);
        if (claim is null)
            throw new BillingFailure(409, "A plan with this name is already being created.");

        var unknown = false;
        try
        {
            try
            {
                var created = await _gateway.Write(MaxioErrorKind.Input, (c, o, ct) => c.Products.CreateProduct(
                    new CreateProductRequest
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
                                IntervalUnit = IntervalUnit.Month
                            }
                        }
                    }, o, ct));
                return PlanCatalog.ToDto(created.Product!);
            }
            catch (BillingFailure f) when (f.Transport)
            {
                // Unknown outcome: look the plan up by the handle we sent.
                try
                {
                    var found = await _gateway.Read((c, o, ct) => c.Products.ReadProductByHandle(
                        new ReadProductByHandleRequest { ApiHandle = handle }, o, ct));
                    if (found.Product != null)
                        return PlanCatalog.ToDto(found.Product);
                }
                catch (BillingFailure g) when (g.Status == 404)
                {
                    throw new BillingFailure(503, "The plan was not created; please try again.", inner: f);
                }
                catch (BillingFailure) { }
                unknown = true;
                await _claims.MarkUnknown(claim, CancellationToken.None);
                throw new BillingFailure(409, "The outcome of the plan request is unknown; check the plan list before retrying.", inner: f);
            }
        }
        finally
        {
            if (!unknown)
                await _claims.Release(claim, CancellationToken.None);
        }
    }

    private async Task EnsureFamily(string familyHandle, string brandName)
    {
        async Task<bool> Exists()
        {
            var families = await _gateway.Read((c, o, ct) => c.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), o, ct));
            return families.Any(f => f.ProductFamily?.Handle == familyHandle && f.ProductFamily.ArchivedAt == null);
        }

        if (await Exists())
            return;

        var claim = await _claims.TryClaim($"family:{familyHandle}", _gateway.Token);
        if (claim is null)
        {
            // Someone else is creating it right now.
            if (await Exists()) return;
            throw new BillingFailure(409, "The brand's plan family is being created; please retry.");
        }
        var unknown = false;
        try
        {
            try
            {
                await _gateway.Write(MaxioErrorKind.Input, (c, o, ct) => c.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brandName, Handle = familyHandle }
                        }
                    }, o, ct));
            }
            catch (BillingFailure f) when (f.Transport)
            {
                if (await Exists()) return;
                unknown = true;
                await _claims.MarkUnknown(claim, CancellationToken.None);
                throw new BillingFailure(409, "The outcome of the brand family request is unknown; please retry.", inner: f);
            }
        }
        finally
        {
            if (!unknown)
                await _claims.Release(claim, CancellationToken.None);
        }
    }

    internal static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    // ---- feature 9 -------------------------------------------------------------------------------

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, CurrencyPriceRequest request)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !currency.All(char.IsLetter))
            throw new BillingFailure(422, "currency must be a 3-letter ISO code.");
        if (request.Price is null || request.Price <= 0)
            throw new BillingFailure(422, "price must be greater than zero.");

        Product? product;
        try
        {
            product = (await _gateway.Read((c, o, ct) => c.Products.ReadProduct(
                new ReadProductRequest { ProductId = planId }, o, ct))).Product;
        }
        catch (BillingFailure f) when (f.Status == 404)
        {
            throw new BillingFailure(404, "Plan not found.");
        }
        if (product?.DefaultProductPricePointId is not int pricePointId)
            throw new BillingFailure(409, "The plan has no price point to price in another currency.");

        // The currency must be one the site defines.
        var site = (await _gateway.Read((c, o, ct) => c.Sites.ReadSite(o, ct))).Site;
        var defined = site?.NonPrimaryCurrencies ?? Array.Empty<string>();
        if (!defined.Any(d => string.Equals(d, currency, StringComparison.OrdinalIgnoreCase)))
            throw new BillingFailure(422, $"{currency} is not a currency this site is set up to price in.");

        // The Maxio field is an integer: a price with fractions cannot be expressed.
        var whole = request.Price.Value;
        if (whole != decimal.Truncate(whole) || whole > int.MaxValue)
            throw new BillingFailure(422, "price must be a whole amount in the currency.");

        var claim = await _claims.TryClaim($"ccy:{planId}:{currency}", _gateway.Token);
        if (claim is null)
            throw new BillingFailure(409, "This currency price is already being created.");

        var unknown = false;
        try
        {
            try
            {
                var created = await _gateway.Write(MaxioErrorKind.Input, (c, o, ct) => c.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices =
                            [
                                new CreateProductCurrencyPrice { Currency = currency, Price = (int)whole, Role = CurrencyPriceRole.Baseline }
                            ]
                        }
                    }, o, ct));
                var row = created.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
                return new CurrencyPriceDto(planId, pricePointId, currency, row?.Price, row?.FormattedPrice);
            }
            catch (BillingFailure f) when (f.Transport)
            {
                // Unknown outcome: read the price point back and look for this currency.
                try
                {
                    var read = await _gateway.Read((c, o, ct) => c.ProductPricePoints.ReadProductPricePoint(
                        new ReadProductPricePointRequest
                        {
                            ProductId = ProductIdModel.Int(planId),
                            PricePointId = PricePointIdModel.Int(pricePointId),
                            CurrencyPrices = true
                        }, o, ct));
                    var row = read.PricePoint.CurrencyPrices?.FirstOrDefault(p =>
                        string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase) && p.Role == CurrencyPriceRole.Baseline);
                    if (row != null)
                        return new CurrencyPriceDto(planId, pricePointId, currency, row.Price, row.FormattedPrice);
                    throw new BillingFailure(503, "The currency price was not created; please try again.", inner: f);
                }
                catch (BillingFailure g) when (g.Status == 503 && !g.Transport) { throw; }
                catch (BillingFailure) { }
                unknown = true;
                await _claims.MarkUnknown(claim, CancellationToken.None);
                throw new BillingFailure(409, "The outcome of the currency price request is unknown; check the plan before retrying.", inner: f);
            }
        }
        finally
        {
            if (!unknown)
                await _claims.Release(claim, CancellationToken.None);
        }
    }

    // ---- feature 10 ------------------------------------------------------------------------------

    public async Task<NextBillingDateResponse> SetNextBillingDate(int subscriptionId, string? date)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingFailure(422, "date is required, as YYYY-MM-DD.");

        Subscription? s;
        try
        {
            s = (await _gateway.Read((c, o, ct) => c.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, o, ct))).Subscription;
        }
        catch (BillingFailure f) when (f.Status == 404)
        {
            throw new BillingFailure(404, "Subscription not found.");
        }
        if (s is null)
            throw new BillingFailure(404, "Subscription not found.");

        // Only a subscription that will actually be billed has a next billing date to move.
        var billing = s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing
            || s.State == SubscriptionState.PastDue || s.State == SubscriptionState.SoftFailure;
        if (!billing)
            throw new BillingFailure(409, $"A subscription in state '{s.State?.Value}' is not billed, so it has no next billing date to set.");

        // Maxio's calendar is the site's: express the date at noon in the site's offset.
        var offset = s.CurrentPeriodEndsAt?.Offset ?? s.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;
        if (day.Date < today)
            throw new BillingFailure(422, "date must not be in the past.");
        var target = new DateTimeOffset(day.Date.AddHours(12), offset);

        Subscription? updated = null;
        try
        {
            updated = (await _gateway.Write(MaxioErrorKind.State, (c, o, ct) => c.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, o, ct))).Subscription;
        }
        catch (BillingFailure f) when (f.Transport)
        {
            // Unknown outcome: re-read.
            try
            {
                updated = (await _gateway.Read((c, o, ct) => c.Subscriptions.ReadSubscription(
                    new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, o, ct))).Subscription;
            }
            catch (BillingFailure) { }
            if (updated is null)
                throw new BillingFailure(409, "The outcome of the request is unknown; check the subscription before retrying.", inner: f);
        }

        // Confirm it took: the next billing moment is the requested day.
        var landed = updated?.CurrentPeriodEndsAt?.ToOffset(offset).Date == day.Date
            || updated?.NextAssessmentAt?.ToOffset(offset).Date == day.Date;
        if (!landed)
            throw new BillingFailure(409, "The billing system did not move the next billing date to that day.");
        return new NextBillingDateResponse(subscriptionId, updated!.State?.Value ?? "", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            updated.CurrentPeriodEndsAt);
    }
}
