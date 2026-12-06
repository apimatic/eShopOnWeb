using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Staff (administrator) features: new plans, plan currency prices, next billing date.</summary>
public class StaffBilling
{
    private readonly MaxioGateway _gw;
    private readonly PlanCatalog _plans;
    private readonly BillingClaims _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<StaffBilling> _logger;

    public StaffBilling(MaxioGateway gw, PlanCatalog plans, BillingClaims claims, IReadRepository<CatalogBrand> brands, ILogger<StaffBilling> logger)
    {
        _gw = gw;
        _plans = plans;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    private static bool Is422(BillingException b) =>
        b.InnerException is MaxioAdvancedBilling.Core.Exceptions.ApiException { StatusCode: System.Net.HttpStatusCode.UnprocessableEntity };

    // ---------------------------------------------------------------- F8

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "Plan 'name' is required.");
        if (request.MonthlyPrice is not { } price || price <= 0) throw new BillingException(400, "Plan 'monthlyPrice' must be a positive amount.");
        if (decimal.Round(price, 2) != price) throw new BillingException(400, "Plan 'monthlyPrice' can have at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "Plan 'brand' is required.");

        // Invariant: the brand is one of the brands in the shop's catalog -- checked before any Maxio call.
        var brands = await _brands.ListAsync(requestAborted);
        var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null)
            throw new BillingException(400, $"Unknown brand '{request.Brand}'. Catalog brands: {string.Join(", ", brands.Select(b => b.Brand))}.");

        var ct = _gw.Begin(requestAborted);
        var family = await EnsureFamilyAsync(brand, ct);
        var priceInCents = (long)decimal.Round(price * 100m, 0);
        var handle = Slug($"{brand.Brand}-{request.Name}");

        // Same handle already made: same family and price is the answer; anything else is a conflict.
        var existing = await FindProductAsync(handle, ct);
        if (existing != null)
        {
            if (existing.ProductFamily?.Id == family.Id && existing.PriceInCents == priceInCents)
                return ShopperBilling.ToPlanDto(existing);
            throw new BillingException(409, $"A plan with handle '{handle}' already exists with different details.");
        }

        var claimKey = $"plan:{brand.Id}:{handle}";
        await _claims.ClaimAsync(claimKey, "create-plan", ct);
        var keepClaim = false;
        try
        {
            Task<ProductResponse> Create() => _gw.Client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = family.Id.ToString()!,
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = request.Name.Trim(),
                        Description = request.Name.Trim(),
                        PriceInCents = priceInCents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle,
                        RequireCreditCard = false,
                    },
                },
            }, cancellationToken: ct);

            async Task<Settled<ProductResponse>> Settle(CancellationToken settleCt)
            {
                var found = await FindProductRawAsync(handle, settleCt);
                return found == null ? Settled<ProductResponse>.NotApplied() : Settled<ProductResponse>.Applied(found);
            }

            ProductResponse created;
            try
            {
                created = await _gw.Write(Create, Settle, "the plan");
            }
            catch (BillingException b) when (Is422(b))
            {
                // Remedy: if the brand's family has gone missing, create it and send the write once more.
                var families = await _gw.Read(() => _gw.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
                if (families.Any(f => f.ProductFamily.Handle == FamilyHandle(brand))) throw;
                _logger.LogWarning("Product family for brand {Brand} was missing; creating it", brand.Brand);
                family = await CreateFamilyAsync(brand, ct);
                created = await _gw.Write(Create, Settle, "the plan");
            }
            return ShopperBilling.ToPlanDto(created.Product);
        }
        catch (BillingException b) when (b.OutcomeUnknown)
        {
            keepClaim = true;
            await _claims.MarkUnknownAsync(claimKey);
            throw;
        }
        finally
        {
            if (!keepClaim) await _claims.ReleaseAsync(claimKey);
        }
    }

    private static string FamilyHandle(CatalogBrand brand) => $"brand-{brand.Id}";

    private static string Slug(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(c) && c < 128 ? c : '-');
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }

    private async Task<ProductFamily> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FamilyHandle(brand);
        var families = await _gw.Read(() => _gw.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        var found = families.Select(f => f.ProductFamily).FirstOrDefault(f => f.Handle == handle);
        return found ?? await CreateFamilyAsync(brand, ct);
    }

    private async Task<ProductFamily> CreateFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FamilyHandle(brand);
        var claimKey = $"family:{brand.Id}";
        try
        {
            await _claims.ClaimAsync(claimKey, "create-family", ct);
        }
        catch (BillingException b) when (b.StatusCode == 409)
        {
            // Another request is making this family right now: re-read and use it.
            var again = await _gw.Read(() => _gw.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            var theirs = again.Select(f => f.ProductFamily).FirstOrDefault(f => f.Handle == handle);
            if (theirs != null) return theirs;
            throw;
        }

        var keepClaim = false;
        try
        {
            async Task<Settled<ProductFamilyResponse>> Settle(CancellationToken settleCt)
            {
                var list = await _gw.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: settleCt);
                var f = list.FirstOrDefault(x => x.ProductFamily.Handle == handle);
                return f == null ? Settled<ProductFamilyResponse>.NotApplied() : Settled<ProductFamilyResponse>.Applied(f);
            }

            try
            {
                var created = await _gw.Write(
                    () => _gw.Client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } },
                    }, cancellationToken: ct),
                    Settle, "the product family");
                return created.ProductFamily;
            }
            catch (BillingException b) when (Is422(b))
            {
                // Remedy: handle taken -- another request made it; re-list and use it.
                var list = await _gw.Read(() => _gw.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
                var f = list.Select(x => x.ProductFamily).FirstOrDefault(x => x.Handle == handle);
                if (f == null) throw;
                return f;
            }
        }
        catch (BillingException b) when (b.OutcomeUnknown)
        {
            keepClaim = true;
            await _claims.MarkUnknownAsync(claimKey);
            throw;
        }
        finally
        {
            if (!keepClaim) await _claims.ReleaseAsync(claimKey);
        }
    }

    private async Task<Product?> FindProductAsync(string handle, CancellationToken ct) =>
        (await _gw.Read(() => FindProductRawAsync(handle, ct)))?.Product;

    private async Task<ProductResponse?> FindProductRawAsync(string handle, CancellationToken ct)
    {
        try
        {
            return await _gw.Client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct);
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.SdkException ex) when (MaxioGateway.IsStatus(ex, 404))
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- F9

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken requestAborted)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !currency.All(char.IsAsciiLetter))
            throw new BillingException(400, "'currency' must be a 3-letter currency code.");
        if (request.Price is not { } price || price <= 0)
            throw new BillingException(400, "'price' must be a positive amount.");
        if (price != decimal.Truncate(price) || price > int.MaxValue)
            throw new BillingException(400, "'price' must be a whole number: Maxio takes whole-number currency prices.");

        var ct = _gw.Begin(requestAborted);

        // Invariant: the plan is an existing, non-archived plan.
        var all = await _plans.ListProductsAsync(ct);
        var plan = all.Products.FirstOrDefault(p => p.Id == planId);
        if (plan == null)
        {
            if (all.Truncated) throw new BillingException(503, "The plan list could not be read in full; try again later.");
            throw new BillingException(404, $"No plan with id {planId}.");
        }

        // Invariant: the currency is one the site has enabled besides its primary one.
        var site = await _plans.SiteAsync(ct);
        // (When the site reports no list at all, Maxio itself is the judge and its refusal is passed on with its reason.)
        if (site.NonPrimaryCurrencies is { Count: > 0 } enabled && !enabled.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"'{currency}' is not enabled on this billing site. Enabled: {string.Join(", ", enabled)}.");
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"'{currency}' is the site's primary currency; plans are already priced in it.");

        if ((plan.TrialPriceInCents ?? 0) > 0 || (plan.InitialChargeInCents ?? 0) > 0)
            throw new BillingException(409, "Plans with a trial price or setup fee need more than one price per currency; not supported here.");
        if (plan.DefaultProductPricePointId is not { } pricePointId)
            throw new BillingException(409, "The plan has no default price point to attach a currency price to.");

        var claimKey = $"currency:{planId}:{currency}";
        await _claims.ClaimAsync(claimKey, "currency-price", ct);
        var keepClaim = false;
        try
        {
            async Task<IReadOnlyList<CurrencyPrice>> ReadPrices(CancellationToken c)
            {
                var pp = await _gw.Client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: c);
                return pp.PricePoint.CurrencyPrices ?? new List<CurrencyPrice>();
            }

            var current = await _gw.Read(() => ReadPrices(ct));
            var existing = current.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

            async Task<Settled<CurrencyPricesResponse>> Settle(CancellationToken settleCt)
            {
                var now = await ReadPrices(settleCt);
                var hit = now.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Price == (double)price);
                return hit == null
                    ? Settled<CurrencyPricesResponse>.NotApplied()
                    : Settled<CurrencyPricesResponse>.Applied(new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice> { hit } });
            }

            CurrencyPricesResponse response;
            if (existing?.Id is { } existingId)
            {
                response = await _gw.Write(() => _gw.Client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = existingId, Price = (double)price } },
                    },
                }, cancellationToken: ct), Settle, "the currency price");
            }
            else
            {
                response = await _gw.Write(() => _gw.Client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice> { new() { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline } },
                    },
                }, cancellationToken: ct), Settle, "the currency price");
            }

            var saved = response.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto(planId, currency, (decimal)(saved?.Price ?? (double)price), saved?.FormattedPrice);
        }
        catch (BillingException b) when (b.OutcomeUnknown)
        {
            keepClaim = true;
            await _claims.MarkUnknownAsync(claimKey);
            throw;
        }
        finally
        {
            if (!keepClaim) await _claims.ReleaseAsync(claimKey);
        }
    }

    // ---------------------------------------------------------------- F10

    public async Task<NextBillingDateResponse> SetNextBillingDateAsync(int subscriptionId, NextBillingDateRequest request, CancellationToken requestAborted)
    {
        if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "'date' is required and must be a real date in YYYY-MM-DD form.");

        var ct = _gw.Begin(requestAborted);
        Subscription sub;
        try
        {
            sub = (await _gw.Read(() => ReadAsync(subscriptionId, ct))).Subscription;
        }
        catch (BillingException b) when (b.StatusCode == 404)
        {
            throw new BillingException(404, "No such subscription.");
        }

        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, "The next billing date can only be set on an active or trialing subscription.");
        if (sub.CurrentPeriodEndsAt is not { } periodEnd)
            throw new BillingException(409, "The subscription has no current billing period to move.");

        // Work in the site's own offset (the one Maxio stamps its timestamps with).
        var offset = periodEnd.Offset;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new BillingException(400, "'date' must be in the future.");
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        var claimKey = $"sub:{subscriptionId}";
        await _claims.ClaimAsync(claimKey, "next-billing-date", ct);
        var keepClaim = false;
        try
        {
            bool Matches(Subscription s) => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == day;

            await _gw.Write(
                () => _gw.Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
                }, cancellationToken: ct),
                async settleCt =>
                {
                    var now = (await ReadAsync(subscriptionId, settleCt)).Subscription;
                    return Matches(now) ? Settled<SubscriptionResponse>.Applied(new SubscriptionResponse { Subscription = now }) : Settled<SubscriptionResponse>.NotApplied();
                },
                "the billing date change");

            // The update response omits next_billing_at; confirm by re-reading.
            var confirmed = (await _gw.Read(() => ReadAsync(subscriptionId, ct))).Subscription;
            if (!Matches(confirmed))
                throw new BillingException(502, "Maxio accepted the change but the subscription does not show the new billing date.");
            return new NextBillingDateResponse(subscriptionId, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        catch (BillingException b) when (b.OutcomeUnknown)
        {
            keepClaim = true;
            await _claims.MarkUnknownAsync(claimKey);
            throw;
        }
        finally
        {
            if (!keepClaim) await _claims.ReleaseAsync(claimKey);
        }
    }

    private Task<SubscriptionResponse> ReadAsync(int id, CancellationToken ct) =>
        _gw.Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
}
