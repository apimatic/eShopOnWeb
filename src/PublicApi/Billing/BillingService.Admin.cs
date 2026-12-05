using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Models.Enums;
using Sdk = MaxioAdvancedBilling.Models;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class BillingService
{
    // ------------------------------------------------------------------ usage for a day

    public async Task<UsageDto> GetUsage(Shopper shopper, int id, string? dateText, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        await ReadOwned(shopper, id, ct);

        var comps = await Run(() => _client.SubscriptionComponents.ListSubscriptionComponents(new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent).ToList();

        // since/until are midnight values and until is inclusive: ask for a wider window and keep the exact day locally.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var result = new List<UsageComponentDto>();
        foreach (var comp in metered)
        {
            var seen = new HashSet<long>();
            decimal sum = 0;
            const int perPage = 200;
            var complete = false;
            for (var page = 1; page <= 500; page++)
            {
                var batch = await Run(() => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = Sdk.AnyOf.SubscriptionIdOrReference.Int(id),
                    ComponentId = Sdk.AnyOf.ComponentIdModel.Int(comp!.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = perPage,
                }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    if (u.Id != null && !seen.Add(u.Id.Value)) continue;
                    sum += QuantityOf(u.Quantity);
                }
                if (batch.Count < perPage) { complete = true; break; }
            }
            if (!complete) throw new BillingException(502, "The usage could not be read completely.");
            result.Add(new UsageComponentDto(comp!.ComponentId!.Value, comp.ComponentHandle, comp.Name, comp.UnitName, sum));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, result.Sum(r => r.Quantity));
    }

    private static decimal QuantityOf(Sdk.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "A usage record carried a quantity that could not be read.");
    }

    // ------------------------------------------------------------------ new plans

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > 60 ? s[..60].Trim('-') : s;
    }

    private static long? ToCents(decimal? price)
    {
        if (price == null || price < 0) return null;
        var cents = price.Value * 100m;
        return cents != decimal.Truncate(cents) ? null : (long)cents;
    }

    public async Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct)
    {
        var name = Regex.Replace(request.Name?.Trim() ?? "", "\\s+", " ");
        if (name.Length == 0) throw new BillingException(400, "name is required.");
        if (Slug(name).Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var cents = ToCents(request.MonthlyPrice) ?? throw new BillingException(400, "monthlyPrice must be zero or more, with at most two decimals.");

        // The brand must be one of the shop's catalog brands.
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        if (request.BrandId == null && string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brandId (or brand) is required.");
        var brand = request.BrandId != null ? brands.FirstOrDefault(b => b.Id == request.BrandId) : null;
        if (request.BrandId != null && brand == null) throw new BillingException(422, $"Brand {request.BrandId} is not in the catalog.");
        if (!string.IsNullOrWhiteSpace(request.Brand))
        {
            var byName = brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byName == null) throw new BillingException(422, $"Brand '{request.Brand}' is not in the catalog.");
            if (brand != null && brand.Id != byName.Id) throw new BillingException(422, "brandId and brand name refer to different brands.");
            brand = byName;
        }
        brand!.ToString();

        var claim = new PlanClaim { BrandId = brand.Id, NameKey = name.ToLowerInvariant(), CreatedAt = DateTimeOffset.UtcNow };
        if (!await TryInsert(claim)) throw new BillingException(409, $"A plan named '{name}' already exists for brand '{brand.Brand}'.");

        try
        {
            var familyHandle = await EnsureFamily(brand.Id, brand.Brand, ct);
            var handle = $"eshop-{brand.Id}-{Slug(name)}";
            Sdk.Product product;
            try
            {
                product = (await Run(() => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new Sdk.CreateOrUpdateProductRequest
                    {
                        Product = new Sdk.CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = name,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                        },
                    },
                }, cancellationToken: ct), Typed422<MaxioAdvancedBilling.Errors.CreateProductError>(e => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null))).Product;
            }
            catch (BillingException ex) when (IsUnknownOutcome(ex))
            {
                var found = await ReadProductByHandle(handle, ct);
                if (found == null) throw new BillingException(ex.StatusCode, "The plan may or may not have been created; check the plan list before trying again.", ex);
                product = found;
            }
            var tracked = await _db.PlanClaims.FirstAsync(c => c.BrandId == brand.Id && c.NameKey == claim.NameKey, ct);
            tracked.MaxioProductId = product.Id;
            await _db.SaveChangesAsync(ct);
            _log.LogInformation("Plan {Handle} created for brand {Brand}", handle, brand.Id);
            return ToDto(product, new Dictionary<int, string> { [brand.Id] = brand.Brand });
        }
        catch (BillingException ex) when (!IsUnknownOutcome(ex))
        {
            await Release(claim);
            throw;
        }
    }

    private async Task<Sdk.Product?> ReadProductByHandle(string handle, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
        catch (SdkException) { return null; }
    }

    /// <summary>The product family of a brand must exist before a product is created in it.</summary>
    private async Task<string> EnsureFamily(int brandId, string brandName, CancellationToken ct)
    {
        var handle = FamilyPrefix + brandId.ToString(CultureInfo.InvariantCulture);
        if (await FamilyExists(handle, ct)) return handle;
        try
        {
            await Run(() => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
            {
                Body = new Sdk.CreateProductFamilyRequest { ProductFamily = new Sdk.CreateProductFamily { Name = brandName, Handle = handle } },
            }, cancellationToken: ct), Typed422<MaxioAdvancedBilling.Errors.CreateProductFamilyError>(e => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null));
        }
        catch (BillingException ex) when (ex.StatusCode == 422 || IsUnknownOutcome(ex))
        {
            // Another caller (or an earlier unknown outcome) may have created it: re-list before giving up.
            if (!await FamilyExists(handle, ct)) throw;
        }
        return handle;
    }

    private async Task<bool> FamilyExists(string handle, CancellationToken ct)
    {
        var families = await Run(() => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
        return families.Any(f => f.ProductFamily?.Handle == handle && f.ProductFamily.ArchivedAt == null);
    }

    // ------------------------------------------------------------------ currency prices

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !currency.All(char.IsAsciiLetter)) throw new BillingException(400, "currency must be a three-letter ISO code.");
        if (request.Price == null || request.Price <= 0) throw new BillingException(400, "price must be greater than zero.");

        var products = await ListOfferedProducts(ct);
        if (products.All(p => p.Id != planId)) throw new BillingException(404, $"Plan {planId} was not found.");

        var site = (await Run(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is not a currency this site can price in.");

        var product = (await Run(() => _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point.");
        if (product.TrialPriceInCents > 0 || product.InitialChargeInCents > 0)
            throw new BillingException(422, "Plans with a trial or an initial charge need more prices than this endpoint sets.");

        var wire = PriceToWire(request.Price.Value);

        var claim = new CurrencyPriceClaim { ProductId = planId, Currency = currency, CreatedAt = DateTimeOffset.UtcNow };
        if (!await TryInsert(claim)) throw new BillingException(409, $"Plan {planId} already has a price in {currency}.");
        try
        {
            try
            {
                await Run(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new Sdk.CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new Sdk.CreateProductCurrencyPrice { Currency = currency, Price = wire, Role = CurrencyPriceRole.Baseline }],
                    },
                }, cancellationToken: ct), Typed422<MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(e => e.TryGetErrorArrayMapResponse1(out var b) ? Json(b) : null));
            }
            catch (BillingException ex) when (IsUnknownOutcome(ex))
            {
                if (!await HasCurrencyPrice(planId, pricePointId, currency, ct))
                    throw new BillingException(ex.StatusCode, "The price may or may not have been saved; read the plan before trying again.", ex);
            }
            return new CurrencyPriceDto(planId, currency, request.Price.Value);
        }
        catch (BillingException ex) when (!IsUnknownOutcome(ex))
        {
            await Release(claim);
            throw;
        }
    }

    private async Task<bool> HasCurrencyPrice(int productId, int pricePointId, string currency, CancellationToken ct)
    {
        try
        {
            var r = await _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = Sdk.AnyOf.ProductIdModel.Int(productId),
                PricePointId = Sdk.AnyOf.PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true,
            }, cancellationToken: ct);
            return r.PricePoint.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)) == true;
        }
        catch (SdkException) { return false; }
    }

    /// <summary>The SDK models a currency price as an int (whole currency units, as the response echoes a double of the same figure).</summary>
    private static int PriceToWire(decimal price)
    {
        if (price != decimal.Truncate(price) || price > int.MaxValue)
            throw new BillingException(400, "price must be a whole number of currency units (Maxio takes an integer here).");
        return (int)price;
    }

    // ------------------------------------------------------------------ next billing date

    public async Task<NextBillingDateDto> SetNextBillingDate(int id, string? dateText, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        if (!await _db.SubscriptionClaims.AsNoTracking().AnyAsync(c => c.MaxioSubscriptionId == id, ct))
            throw new BillingException(404, "Subscription not found.");

        var sub = await ReadSub(id, ct);
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new BillingException(400, "date must be in the future.");
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription that is {St(sub)} is not billed, so it has no next billing date to set.");
        if (sub.CancelAtEndOfPeriod == true)
            throw new BillingException(409, "The subscription is set to cancel at the end of its period and will not be billed.");

        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        var after = await Settle(() => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new Sdk.UpdateSubscriptionRequest { Subscription = new Sdk.UpdateSubscription { NextBillingAt = at } },
        }, cancellationToken: ct),
            id, s => MatchesDay(s, day), "The next billing date could not be set.", ct,
            Typed422<MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null));
        if (!MatchesDay(after, day)) after = await ReadSub(id, ct);
        if (!MatchesDay(after, day)) throw new BillingException(502, "The billing system did not apply the new billing date.");
        _log.LogInformation("Next billing date of subscription {SubscriptionId} set to {Date}", id, day);
        return new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static bool MatchesDay(Sdk.Subscription s, DateOnly day) =>
        s.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(s.CurrentPeriodEndsAt.Value.DateTime) == day;
}
