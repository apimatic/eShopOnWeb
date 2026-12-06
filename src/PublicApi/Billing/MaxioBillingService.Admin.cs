using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class MaxioBillingService
{
    // ---------------------------------------------------------------- admin: plans

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice must be greater than zero with at most two decimals.");
        if (brandId is null) throw new BillingException(400, "A brand is required.");
        using var cts = Budget(ct);
        var token = cts.Token;

        var brand = await _brands.GetByIdAsync(brandId.Value, token);
        if (brand is null) throw new BillingException(404, $"There is no catalog brand with id {brandId}.");

        var slug = new string(name.Trim().ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
        if (slug.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");
        var handle = $"plan-{brand.Id}-{slug}";
        var family = FamilyHandle(brand.Id);
        var key = $"plan:{brand.Id}:{slug}";
        await TakeClaim(key, handle, "A plan with that name already exists for the brand.", token);

        try
        {
            Product product;
            try
            {
                product = await CreateProductCall(family, handle, name.Trim(), monthlyPrice.Value, token);
            }
            catch (MaxioRefusal r) when (r.Status == HttpStatusCode.NotFound)
            {
                // the brand's product family is missing: create it (or re-read it when another request just did), then send once more
                await EnsureFamily(family, brand.Brand, token);
                product = await CreateProductCall(family, handle, name.Trim(), monthlyPrice.Value, token);
            }
            await SetClaimRef(key, product.Id?.ToString(CultureInfo.InvariantCulture) ?? handle);
            return new PlanDto(product.Id ?? 0, product.Handle ?? handle, product.Name ?? name.Trim(),
                (product.PriceInCents ?? 0) / 100m, product.Interval ?? 1, product.IntervalUnit?.Value ?? "month", brand.Id, brand.Brand);
        }
        catch (MaxioRefusal r) { await ReleaseClaim(key); throw ToBilling(r); }
        catch (BillingException) { if (!_keepClaim) await ReleaseClaim(key); throw; }
    }

    private async Task<Product> CreateProductCall(string family, string handle, string name, decimal price, CancellationToken ct)
    {
        try
        {
            var created = await Call<ProductResponse, CreateProductError>(() => _maxio.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = "handle:" + family,
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name, Handle = handle, Description = name,
                        PriceInCents = (long)decimal.Round(price * 100m), Interval = 1, IntervalUnit = IntervalUnit.Month
                    }
                }
            }, NoRetry, ct), e => ErrList(e.TryGetErrorListResponse1(out var v), v, e));
            return created.Product;
        }
        catch (MaxioUnknownOutcome u)
        {
            try { return (await CallRaw(() => _maxio.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct))).Product; }
            catch (MaxioRefusal) { _keepClaim = true; throw Unknown("Creating the plan", u); }
            catch (MaxioUnknownOutcome) { _keepClaim = true; throw Unknown("Creating the plan", u); }
        }
    }

    private async Task EnsureFamily(string handle, string brandName, CancellationToken ct)
    {
        try
        {
            await Call<ProductFamilyResponse, CreateProductFamilyError>(() => _maxio.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
                }, NoRetry, ct), e => ErrList(e.TryGetErrorListResponse1(out var v), v, e));
        }
        catch (MaxioRefusal r) when ((int)r.Status == 422)
        {
            // the handle is taken: another request made the family, so re-read it
            if (!await FamilyExists(handle, ct)) throw r;
        }
        catch (MaxioUnknownOutcome u)
        {
            try { if (!await FamilyExists(handle, ct)) throw Unknown("Creating the product family", u); }
            catch (MaxioRefusal) { throw Unknown("Creating the product family", u); }
            catch (MaxioUnknownOutcome) { throw Unknown("Creating the product family", u); }
        }
    }

    /// <summary>Re-read the brand's family by the handle we set (the read operation takes only an id, so the list is searched).</summary>
    private async Task<bool> FamilyExists(string handle, CancellationToken ct)
    {
        var families = await CallRaw(() => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        return families.Any(f => string.Equals(f.ProductFamily.Handle, handle, StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- admin: currency price

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "A currency is required.");
        // Maxio's currency price member is a whole number of currency units; a fractional price cannot be sent, so refuse it
        if (price is null || price <= 0 || decimal.Truncate(price.Value) != price || price > int.MaxValue)
            throw new BillingException(400, "price must be a whole number of currency units greater than zero.");
        var code = currency.Trim().ToUpperInvariant();
        using var cts = Budget(ct);
        var token = cts.Token;

        var (plans, partial) = await ListPlansCore(token);
        if (!plans.Any(p => p.Id == planId))
            throw new BillingException(partial ? 422 : 404, partial ? "The plan catalog is too large to verify this plan." : $"There is no plan with id {planId}.");

        IReadOnlyList<string> nonPrimary;
        try
        {
            var site = await CallRaw(() => _maxio.Sites.ReadSite(cancellationToken: token));
            nonPrimary = site.Site.NonPrimaryCurrencies ?? new List<string>();
        }
        catch (MaxioRefusal r) { throw ToBilling(r); }
        catch (MaxioUnknownOutcome u) { throw Unknown("Reading the billing site", u); }
        if (!nonPrimary.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"Currency '{code}' is not a non-primary currency configured on the billing site.");

        var key = $"price:{planId}:{code}";
        await TakeClaim(key, null, $"A {code} price for this plan was already set.", token);
        try
        {
            var product = (await CallRaw(() => _maxio.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: token))).Product;
            var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");
            try
            {
                await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _maxio.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<CreateProductCurrencyPrice>
                            {
                                new() { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, NoRetry, token), e => e.TryGetErrorArrayMapResponse1(out var v) ? DescribeAny(v) : TypedReason(e));
            }
            catch (MaxioUnknownOutcome u)
            {
                // settle: re-read the price point with its currency prices
                bool landed;
                try
                {
                    var pp = await CallRaw(() => _maxio.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                    {
                        ProductId = ProductIdModel.Int(planId), PricePointId = PricePointIdModel.Int(pricePointId), CurrencyPrices = true
                    }, cancellationToken: token));
                    landed = pp.PricePoint.CurrencyPrices?.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) == true;
                }
                catch (MaxioRefusal) { _keepClaim = true; throw Unknown("Setting the currency price", u); }
                catch (MaxioUnknownOutcome) { _keepClaim = true; throw Unknown("Setting the currency price", u); }
                if (!landed) { _keepClaim = true; throw Unknown("Setting the currency price", u); }
            }
            await SetClaimRef(key, pricePointId.ToString(CultureInfo.InvariantCulture));
            return new CurrencyPriceDto(planId, code, price.Value);
        }
        catch (MaxioRefusal r) { await ReleaseClaim(key); throw ToBilling(r); }
        catch (MaxioUnknownOutcome u) { await ReleaseClaim(key); throw Unknown("Setting the currency price", u); }
        catch (BillingException) { if (!_keepClaim) await ReleaseClaim(key); throw; }
    }

    // ---------------------------------------------------------------- admin: next billing date

    public async Task<NextBillingDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real date as YYYY-MM-DD.");
        using var cts = Budget(ct);
        var token = cts.Token;

        var sub = await ReadSub(id, token);
        var productHandle = sub.Product?.Handle;
        if (productHandle is null) throw new BillingException(404, "Subscription not found.");
        var (plans, partial) = await ListPlansCore(token);
        if (!plans.Any(p => p.Handle == productHandle))
            throw new BillingException(partial ? 422 : 404, "Subscription not found among the plans this shop offers.");
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure))
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' is not billed, so it has no next billing date to set.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (target <= DateTimeOffset.UtcNow) throw new BillingException(400, "The next billing date must be in the future.");

        try
        {
            await Call<SubscriptionResponse, UpdateSubscriptionError>(() => _maxio.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: token), e => ErrList(e.TryGetErrorListResponse1(out var v), v, e));
        }
        catch (MaxioRefusal r) { throw ToBilling(r); }
        catch (MaxioUnknownOutcome u)
        {
            var now = await ReadSub(id, token);
            if (now.CurrentPeriodEndsAt is null || DateOnly.FromDateTime(now.CurrentPeriodEndsAt.Value.DateTime) != day)
                throw Unknown("Setting the next billing date", u);
        }
        var after = await ReadSub(id, token);
        return new NextBillingDto(id, after.CurrentPeriodEndsAt);
    }
}
