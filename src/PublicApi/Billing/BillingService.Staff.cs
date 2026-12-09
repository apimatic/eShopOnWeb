using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class BillingService
{
    // ───────────────────────── usage ─────────────────────────

    /// <summary>F7: metered usage on one (site-local) calendar day.</summary>
    public async Task<UsageResponse> GetUsageAsync(string? userName, int subscriptionId, string? date, CancellationToken ct)
    {
        var user = RequireUser(userName);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.Invalid("date is required, as YYYY-MM-DD.");
        using var cts = Budget(ct);
        var token = cts.Token;
        await OwnedAsync(user, subscriptionId, token);

        var comps = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, ReadOpts, token));

        var result = new List<ComponentUsageDto>();
        var truncated = false;
        foreach (var cr in comps)
        {
            var c = cr.Component;
            if (c?.ComponentId == null) continue;
            if (c.Kind != ComponentKind.MeteredComponent && c.Kind != ComponentKind.PrepaidUsageComponent) continue;
            var componentId = c.ComponentId.Value;

            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                var pageNo = page;
                var list = await Call(() => _client.SubscriptionComponents.ListUsages(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = subscriptionId,
                    ComponentId = componentId,
                    // Widened window; the exact site-local day is cut below from the offset Maxio returns.
                    SinceDate = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    Page = pageNo,
                    PerPage = PerPage,
                }, ReadOpts, token));
                foreach (var ur in list)
                {
                    var u = ur.Usage;
                    if (u.CreatedAt == null) continue;
                    // .DateTime keeps the site offset Maxio returned (no UTC conversion).
                    if (DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto { Id = u.Id, CreatedAt = u.CreatedAt, Memo = u.Memo, Quantity = QuantityOf(u.Quantity) });
                }
                if (list.Count < PerPage) break;
                if (page >= MaxUsagePages) { truncated = true; break; }
            }
            result.Add(new ComponentUsageDto
            {
                ComponentId = componentId,
                ComponentHandle = c.ComponentHandle,
                Name = c.Name,
                UnitName = c.UnitName,
                Entries = entries,
                Total = entries.Sum(e => e.Quantity),
            });
        }
        return new UsageResponse { Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Components = result, Truncated = truncated };
    }

    private static decimal QuantityOf(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ───────────────────────── staff: plans ─────────────────────────

    private static string Slug(string name) => Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    /// <summary>F8: add a plan (name, monthly price, brand).</summary>
    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw BillingException.Invalid("name is required.");
        if (name.Trim().Length > 255) throw BillingException.Invalid("name is too long.");
        var handle = Slug(name);
        if (handle.Length == 0) throw BillingException.Invalid("name must contain letters or digits.");
        if (monthlyPrice == null || monthlyPrice <= 0) throw BillingException.Invalid("monthlyPrice must be greater than zero.");
        var cents = monthlyPrice.Value * 100m;
        if (cents != decimal.Truncate(cents) || cents > int.MaxValue)
            throw BillingException.Invalid("monthlyPrice must have at most two decimals and be a sensible amount.");
        if (string.IsNullOrWhiteSpace(brand)) throw BillingException.Invalid("brand is required.");

        using var cts = Budget(ct);
        var token = cts.Token;
        var brands = await _brands.ListAsync(token);
        var catalogBrand = brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw BillingException.Invalid($"'{brand}' is not a brand in the catalog.");

        var familyId = await EnsureFamilyAsync(catalogBrand, token);

        var key = $"plan:{handle}";
        if (!await _claims.TryClaimAsync(key, token))
            throw BillingException.Conflict("A plan with this name already exists or is being created.");
        try
        {
            var created = await Call<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = $"{name.Trim()} ({catalogBrand.Brand})",
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        },
                    },
                }, WriteOpts, token),
                e => e.TryGetErrorListResponse1(out var b) ? ErrList(b) : null);
            var p = created.Product;
            await _claims.CompleteAsync(key, p.Id?.ToString(CultureInfo.InvariantCulture), token);
            _logger.LogInformation("Created plan {Handle} in brand {Brand}", handle, catalogBrand.Brand);
            var site = await SiteAsync(token);
            return ToDto(new PlanEntry(p, catalogBrand), site.Currency);
        }
        catch (BillingException be) when (be.InnerException is MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException)
        {
            Product? existing;
            try
            {
                existing = (await Call(() => _client.Products.ReadProductByHandle(
                    new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, ReadOpts, token))).Product;
            }
            catch (BillingException r) when (r.Status == 404) { existing = null; }
            catch (BillingException) { throw new BillingException(504, "The outcome of the plan creation is unknown; check the plan list before retrying.", be); }
            if (existing != null)
            {
                await _claims.CompleteAsync(key, existing.Id?.ToString(CultureInfo.InvariantCulture), token);
                var site = await SiteAsync(token);
                return ToDto(new PlanEntry(existing, catalogBrand), site.Currency);
            }
            await _claims.ReleaseAsync(key);
            throw;
        }
        catch (BillingException)
        {
            await _claims.ReleaseAsync(key);
            throw;
        }
    }

    private async Task<int> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FamilyPrefix + brand.Id.ToString(CultureInfo.InvariantCulture);
        async Task<int?> Find()
        {
            var fams = await Call(() => _client.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), ReadOpts, ct));
            return fams.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
        }

        var id = await Find();
        if (id != null) return id.Value;

        var key = $"family:{brand.Id}";
        if (!await _claims.TryClaimAsync(key, ct))
        {
            id = await Find();
            if (id != null) return id.Value;
            var existing = await _claims.GetAsync(key, ct);
            if (existing != null && DateTime.UtcNow - existing.CreatedUtc > TimeSpan.FromMinutes(5))
            {
                await _claims.ReleaseAsync(key);
                if (!await _claims.TryClaimAsync(key, ct)) throw BillingException.Conflict("The brand is being set up, retry shortly.");
            }
            else throw BillingException.Conflict("The brand is being set up, retry shortly.");
        }
        try
        {
            var created = await Call<ProductFamilyResponse, CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } },
                }, WriteOpts, ct),
                e => e.TryGetErrorListResponse1(out var b) ? ErrList(b) : null);
            var fid = created.ProductFamily?.Id ?? throw new BillingException(502, "The billing system returned no product family.");
            await _claims.CompleteAsync(key, fid.ToString(CultureInfo.InvariantCulture), ct);
            return fid;
        }
        catch (BillingException be) when (be.InnerException is MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException)
        {
            int? landed;
            try { landed = await Find(); }
            catch (BillingException) { throw new BillingException(504, "The brand setup outcome is unknown; retry shortly.", be); }
            if (landed != null)
            {
                await _claims.CompleteAsync(key, landed.Value.ToString(CultureInfo.InvariantCulture), ct);
                return landed.Value;
            }
            await _claims.ReleaseAsync(key);
            throw;
        }
        catch (BillingException)
        {
            await _claims.ReleaseAsync(key);
            throw;
        }
    }

    /// <summary>F9: price a plan in another currency.</summary>
    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw BillingException.Invalid("currency must be a three-letter currency code.");
        if (price == null || price <= 0) throw BillingException.Invalid("price must be greater than zero.");
        if (price != decimal.Round(price.Value, 2)) throw BillingException.Invalid("price must have at most two decimals.");
        var cur = currency.Trim().ToUpperInvariant();

        using var cts = Budget(ct);
        var token = cts.Token;
        var (plans, _) = await CatalogueAsync(token);
        var plan = plans.FirstOrDefault(p => p.Product.Id == planId) ?? throw BillingException.NotFound("Plan not found.");
        var site = await SiteAsync(token);
        if (string.Equals(site.Currency, cur, StringComparison.OrdinalIgnoreCase))
            throw BillingException.Invalid($"{cur} is the plan's own currency; change the plan price instead.");
        if (!site.NonPrimary.Any(c => string.Equals(c, cur, StringComparison.OrdinalIgnoreCase)))
            throw BillingException.Invalid($"{cur} is not enabled for pricing on this billing site.");

        var key = $"cur:{planId}:{cur}";
        if (!await _claims.TryClaimAsync(key, token))
            throw BillingException.Conflict("A price change for this plan and currency is in progress.");
        try
        {
            var pricePointId = plan.Product.DefaultProductPricePointId
                ?? throw new BillingException(502, "The plan has no default price point.");
            var read = await Call(() => _client.ProductPricePoints.ReadProductPricePoint(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, ReadOpts, token));
            var existing = read.PricePoint.CurrencyPrices?.FirstOrDefault(c =>
                string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline)
                ?? read.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));

            int? currencyPriceId = existing?.Id;
            var exact = (double)price.Value;
            var needsUpdate = existing != null;
            try
            {
                if (existing == null)
                {
                    // Create takes a whole number; an exact fractional price is applied by the update that follows.
                    var rounded = (int)Math.Round(price.Value, MidpointRounding.AwayFromZero);
                    var created = await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.CreateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = cur, Price = rounded, Role = CurrencyPriceRole.Baseline } },
                            },
                        }, WriteOpts, token),
                        e => e.TryGetErrorArrayMapResponse1(out var b) ? Describe(b) : null);
                    currencyPriceId = created.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase))?.Id;
                    needsUpdate = price.Value != rounded;
                }
                if (needsUpdate)
                {
                    if (currencyPriceId == null) throw new BillingException(502, "The billing system returned no currency price id.");
                    var cpId = currencyPriceId.Value;
                    await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = cpId, Price = exact } } },
                        }, ReadOpts, token),
                        e => e.TryGetErrorArrayMapResponse1(out var b) ? Describe(b) : null);
                }
            }
            catch (BillingException be) when (be.InnerException is MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException)
            {
                // Unknown outcome: read the price point back and see whether the price is there.
                bool landed;
                try
                {
                    var after = await Call(() => _client.ProductPricePoints.ReadProductPricePoint(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                        { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, ReadOpts, token));
                    var got = after.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));
                    landed = got?.Price != null && Math.Abs(got.Price.Value - exact) < 0.0001;
                }
                catch (BillingException) { throw new BillingException(504, "The outcome of the price change is unknown; read the plan back before retrying.", be); }
                if (!landed) throw;
            }
            _logger.LogInformation("Priced plan {PlanId} in {Currency}", planId, cur);
            return new CurrencyPriceDto { PlanId = planId, Currency = cur, Price = price.Value };
        }
        finally
        {
            await _claims.ReleaseAsync(key);
        }
    }

    // ───────────────────────── staff: next billing date ─────────────────────────

    /// <summary>F10: set the date a subscriber is next billed.</summary>
    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int subscriptionId, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.Invalid("date is required, as YYYY-MM-DD.");
        using var cts = Budget(ct);
        var token = cts.Token;
        var sub = await ReadRawAsync(subscriptionId, null, token);
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
            throw BillingException.Conflict($"The next billing date of a {sub.State?.Value} subscription cannot be changed.");

        // Site-local "today" and offset come from the subscription's own timestamps.
        var offset = (sub.CurrentPeriodEndsAt ?? sub.CreatedAt)?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw BillingException.Invalid("The next billing date must be in the future.");

        var key = $"op:{subscriptionId}";
        if (!await _claims.TryClaimAsync(key, token))
            throw BillingException.Conflict("Another change to this subscription is in progress.");
        try
        {
            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
            try
            {
                await Call<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                    }, ReadOpts, token),
                    e => e.TryGetErrorListResponse1(out var b) ? ErrList(b) : null);
            }
            catch (BillingException be) when (be.InnerException is MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException)
            {
                bool landed;
                try
                {
                    var after = await ReadRawAsync(subscriptionId, WriteOpts, token);
                    landed = after.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(after.CurrentPeriodEndsAt.Value.DateTime) == day;
                }
                catch (BillingException) { throw new BillingException(504, "The outcome of the change is unknown; read the subscription before retrying.", be); }
                if (!landed) throw;
            }
            _logger.LogInformation("Next billing date of subscription {Id} set to {Date}", subscriptionId, day);
            return new NextBillingDateDto { SubscriptionId = subscriptionId, NextBillingDate = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        }
        finally
        {
            await _claims.ReleaseAsync(key);
        }
    }
}
