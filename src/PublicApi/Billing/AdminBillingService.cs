using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models.AnyOf;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using E = MaxioAdvancedBilling.Models.Enums;
using M = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Staff-facing billing flows (administrators only; authorisation is on the endpoints).</summary>
public class AdminBillingService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioCaller _maxio;
    private readonly IRepository<BillingClaim> _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly IAppLogger<AdminBillingService> _logger;

    public AdminBillingService(MaxioAdvancedBillingClient client, MaxioCaller maxio, IRepository<BillingClaim> claims,
        IReadRepository<CatalogBrand> brands, IAppLogger<AdminBillingService> logger)
    {
        _client = client;
        _maxio = maxio;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    private static string? Detail(M.ErrorListResponse1? l) => MaxioCaller.Join(l?.Errors);

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        return string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    // ---------- create plan ----------

    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
        => _maxio.Bounded(ct, async token =>
        {
            var name = request.Name?.Trim();
            if (string.IsNullOrEmpty(name)) throw new BillingException(400, "name is required.");
            var handle = Slug(name);
            if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
            if (request.MonthlyPrice is null or < 0 || decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice)
                throw new BillingException(400, "monthlyPrice must be zero or more with at most two decimals.");
            var cents = (long)decimal.Round(request.MonthlyPrice.Value * 100m, 0);

            // Invariant: the brand must be one of the shop's catalog brands.
            var catalogBrands = await _brands.ListAsync(token);
            CatalogBrand? brand = request.BrandId != null && string.IsNullOrWhiteSpace(request.Brand)
                ? catalogBrands.FirstOrDefault(b => b.Id == request.BrandId)
                : !string.IsNullOrWhiteSpace(request.Brand) && request.BrandId == null
                    ? catalogBrands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand!.Trim(), StringComparison.OrdinalIgnoreCase))
                    : null;
            if (brand == null)
                throw new BillingException(request.BrandId != null == !string.IsNullOrWhiteSpace(request.Brand) ? 400 : 422,
                    "Give exactly one of brand/brandId, naming a brand in the shop's catalog.");

            var claimKey = $"plan:{handle}";
            if (await ClaimStore.TryClaimAsync(_claims, new BillingClaim(claimKey, null), token) != null)
                throw new BillingException(409, $"A plan '{handle}' already exists or is being created.");

            try
            {
                var familyId = await EnsureFamilyAsync(brand.Brand, token);
                var product = await CreateProductAsync(familyId, name, handle, cents, brand.Brand, token);
                return GetPlan(product);
            }
            catch (BillingException b) when (b.StatusCode is >= 400 and < 500)
            {
                await ReleaseAsync(claimKey, token);
                throw;
            }
        });

    private static PlanDto GetPlan(M.Product p)
        => BillingService.ToPlan(p) ?? throw new BillingException(502, "Billing returned an unusable plan.");

    private async Task ReleaseAsync(string key, CancellationToken ct)
    {
        try
        {
            var claim = await _claims.GetByIdAsync(key, ct);
            if (claim != null) await _claims.DeleteAsync(claim, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Could not release billing claim: {ex.Message}");
        }
    }

    private async Task<M.ProductFamilyResponse?> FindFamilyAsync(string brand, CancellationToken ct)
    {
        var all = await _maxio.Read<IReadOnlyList<M.ProductFamilyResponse>, RawError>("ListProductFamilies",
            () => _client.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
        return all.FirstOrDefault(f => string.Equals(f.ProductFamily?.Name, brand, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<int> EnsureFamilyAsync(string brand, CancellationToken ct)
    {
        var existing = await FindFamilyAsync(brand, ct);
        if (existing?.ProductFamily?.Id != null) return existing.ProductFamily.Id.Value;

        var res = await _maxio.Write<M.ProductFamilyResponse, CreateProductFamilyError>("CreateProductFamily",
            () => _client.ProductFamilies.CreateProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new M.CreateProductFamilyRequest
                    {
                        ProductFamily = new M.CreateProductFamily { Name = brand, Handle = Slug(brand) }
                    }
                }, MaxioCaller.NoRetry, ct),
            detail: e => e.TryGetErrorListResponse1(out var l) ? Detail(l) : null,
            // Refusal remedy: the family handle is taken because another request just made it -> use it.
            remedy: _ => FindFamilyAsync(brand, ct),
            reread: () => FindFamilyAsync(brand, ct));
        return res.ProductFamily?.Id ?? throw new BillingException(502, "Billing returned no product family.");
    }

    private async Task<M.Product> CreateProductAsync(int familyId, string name, string handle, long cents, string brand, CancellationToken ct)
    {
        async Task<M.ProductResponse?> ReadByHandle()
        {
            try
            {
                return await _maxio.Read<M.ProductResponse, RawError>("ReadProductByHandle",
                    () => _client.Products.ReadProductByHandle(
                        new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct));
            }
            catch (BillingException b) when (b.StatusCode == 404) { return null; }
        }

        // Only an identical plan counts as "already done"; a different plan under the same handle is a conflict.
        async Task<M.ProductResponse?> SameAlreadyThere()
        {
            var found = await ReadByHandle();
            if (found?.Product == null) return null;
            if (found.Product.PriceInCents == cents &&
                string.Equals(found.Product.ProductFamily?.Name, brand, StringComparison.OrdinalIgnoreCase))
                return found;
            throw new BillingException(409, $"A different plan with handle '{handle}' already exists.");
        }

        var res = await _maxio.Write<M.ProductResponse, CreateProductError>("CreateProduct",
            () => _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new M.CreateOrUpdateProductRequest
                {
                    Product = new M.CreateOrUpdateProduct
                    {
                        Name = name,
                        Description = name,
                        Handle = handle,
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = E.IntervalUnit.Month,
                    }
                }
            }, MaxioCaller.NoRetry, ct),
            detail: e => e.TryGetErrorListResponse1(out var l) ? Detail(l) : null,
            remedy: _ => SameAlreadyThere(),
            reread: SameAlreadyThere);
        return res.Product ?? throw new BillingException(502, "Billing returned no plan.");
    }

    // ---------- currency price ----------

    public Task<CurrencyPriceResponse> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct)
        => _maxio.Bounded(ct, async token =>
        {
            var currency = request.Currency?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !currency.All(char.IsLetter))
                throw new BillingException(400, "currency must be a three-letter code.");
            if (request.Price is null or <= 0 || decimal.Round(request.Price.Value, 2) != request.Price)
                throw new BillingException(400, "price must be greater than zero with at most two decimals.");
            var price = (double)request.Price.Value;

            // Invariant: planId must be a plan the plans list offers.
            var (plans, complete) = await BillingService.WalkPlansAsync(_client, _maxio, token);
            if (plans.All(p => p.Id != planId))
                throw complete ? new BillingException(404, "Plan not found.") : new BillingException(503, "The plan list could not be read completely; try again.");

            // Invariant: the currency must be a site currency other than the primary.
            var site = (await _maxio.Read<M.SiteResponse, RawError>("ReadSite", () => _client.Sites.ReadSite(cancellationToken: token))).Site;
            if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase) ||
                site.NonPrimaryCurrencies == null ||
                !site.NonPrimaryCurrencies.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
                throw new BillingException(422, $"{currency} is not an additional currency enabled on the billing site (enabled: {(site.NonPrimaryCurrencies is { Count: > 0 } ? string.Join(", ", site.NonPrimaryCurrencies) : "none")}; primary: {site.Currency}).");

            var product = (await _maxio.Read<M.ProductResponse, RawError>("ReadProduct",
                () => _client.Products.ReadProduct(new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId },
                    cancellationToken: token))).Product;
            var pricePointId = product?.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");

            async Task<M.ProductPricePoint> ReadPoint()
                => (await _maxio.Read<M.ProductPricePointResponse, RawError>("ReadProductPricePoint",
                    () => _client.ProductPricePoints.ReadProductPricePoint(new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                    {
                        ProductId = ProductIdModel.Int(planId),
                        PricePointId = PricePointIdModel.Int(pricePointId),
                        CurrencyPrices = true,
                    }, cancellationToken: token))).PricePoint;

            var point = await ReadPoint();
            if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
                throw new BillingException(422, "The plan has a trial or setup price; currency prices for those are not supported here.");

            var claimKey = $"ccy:{planId}:{currency}";
            if (await ClaimStore.TryClaimAsync(_claims, new BillingClaim(claimKey, null), token) != null)
                throw new BillingException(409, "A price for this plan and currency is being saved.");

            try
            {
                async Task<M.CurrencyPricesResponse?> UpdateExisting(int id)
                    => await _maxio.Write<M.CurrencyPricesResponse, UpdateProductCurrencyPricesError>("UpdateProductCurrencyPrices",
                        () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                            new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new M.UpdateCurrencyPricesRequest
                                {
                                    CurrencyPrices = [new M.UpdateCurrencyPrice { Id = id, Price = price }]
                                }
                            }, MaxioCaller.NoRetry, token),
                        detail: ArrayMapDetail,
                        reread: async () =>
                        {
                            var p = await ReadPoint();
                            var cp = p.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                            return cp?.Price == price ? new M.CurrencyPricesResponse { CurrencyPrices = [] } : null;
                        });

                M.CurrencyPrice? Existing(M.ProductPricePoint p)
                    => p.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

                var existing = Existing(point);
                if (existing?.Id != null)
                {
                    await UpdateExisting(existing.Id.Value);
                }
                else
                {
                    // The create call takes whole units; a fractional price is then set exactly with an update.
                    var whole = (int)Math.Floor(price);
                    await _maxio.Write<M.CurrencyPricesResponse, CreateProductCurrencyPricesError>("CreateProductCurrencyPrices",
                        () => CreateCurrency(pricePointId, currency, whole, token),
                        detail: ArrayMapDetail,
                        // Refusal remedy: the currency price already exists (another request just made it) -> update that one.
                        remedy: async _ =>
                        {
                            var again = Existing(await ReadPoint());
                            return again?.Id == null ? null : await UpdateExisting(again.Id.Value);
                        },
                        reread: async () => Existing(await ReadPoint()) != null ? new M.CurrencyPricesResponse { CurrencyPrices = [] } : null);
                    var created = Existing(await ReadPoint());
                    if (created?.Id == null) throw new BillingException(502, "Billing did not store the currency price.");
                    if (created.Price != price) await UpdateExisting(created.Id.Value);
                }

                var final = Existing(await ReadPoint());
                if (final?.Price == null) throw new BillingException(502, "Billing did not store the currency price.");
                return new CurrencyPriceResponse(planId, currency, final.Price.Value);
            }
            finally
            {
                await ReleaseAsync(claimKey, token); // in-flight marker only
            }
        });

    private Task<M.CurrencyPricesResponse> CreateCurrency(int pricePointId, string currency, int whole, CancellationToken token)
        => _client.ProductPricePoints.CreateProductCurrencyPrices(
            new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new M.CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new M.CreateProductCurrencyPrice { Currency = currency, Price = whole, Role = E.CurrencyPriceRole.Baseline }]
                }
            }, MaxioCaller.NoRetry, token);

    private static string? ArrayMapDetail(M.ErrorArrayMapResponse1? e)
        => e?.Errors == null ? null : string.Join("; ", e.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private static string? ArrayMapDetail(CreateProductCurrencyPricesError e)
        => e.TryGetErrorArrayMapResponse1(out var m) ? ArrayMapDetail(m) : null;

    private static string? ArrayMapDetail(UpdateProductCurrencyPricesError e)
        => e.TryGetErrorArrayMapResponse1(out var m) ? ArrayMapDetail(m) : null;

    // ---------- next billing date ----------

    private static readonly E.SubscriptionState[] RenewingStates =
    [
        E.SubscriptionState.Active, E.SubscriptionState.Trialing, E.SubscriptionState.PastDue,
        E.SubscriptionState.SoftFailure, E.SubscriptionState.Assessing,
    ];

    public Task<NextBillingDateResponse> SetNextBillingDateAsync(int id, NextBillingDateRequest request, CancellationToken ct)
        => _maxio.Bounded(ct, async token =>
        {
            if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required and must be formatted yyyy-MM-dd.");

            var sub = await BillingService.ReadSubscriptionAsync(_client, _maxio, id, token);
            if (sub.State == null || !RenewingStates.Any(s => sub.State == s))
                throw new BillingException(409, $"A subscription that is {sub.State?.Value ?? "in an unknown state"} is not billed on a date.");

            // Maxio reads a date-only value in the site's time zone; the subscription's own offset is the site offset.
            var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (day <= today)
                throw new BillingException(400, "The next billing date must be after today.");
            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

            async Task<M.SubscriptionResponse?> Landed()
            {
                var now = await BillingService.ReadSubscriptionAsync(_client, _maxio, id, token);
                return now.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(now.CurrentPeriodEndsAt.Value.DateTime) == day
                    ? new M.SubscriptionResponse { Subscription = now } : null;
            }

            await _maxio.Write<M.SubscriptionResponse, UpdateSubscriptionError>("UpdateSubscription",
                () => _client.Subscriptions.UpdateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { NextBillingAt = at } }
                    }, MaxioCaller.NoRetry, token),
                detail: e => e.TryGetErrorListResponse1(out var l) ? Detail(l) : null,
                reread: Landed);

            if (await Landed() == null)
                throw new BillingException(502, "Billing did not store the requested billing date.");
            return new NextBillingDateResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        });
}
