using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class BillingService
{
    // ------------------------------------------------------------ admin: plans

    public async Task<PlanDto> CreatePlan(CreatePlanRequest req, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.Price is null || req.Price < 0) throw new BillingException(400, "price (monthly, non-negative) is required.");
        var cents = decimal.Round(req.Price.Value * 100, 0, MidpointRounding.AwayFromZero);
        if (cents > int.MaxValue) throw new BillingException(400, "price is too large.");

        using var budget = MaxioCaller.StartBudget(requestAborted);
        var ct = budget.Token;
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        var brand = ResolveBrand(req, brands);

        var slug = Slug(req.Name!);
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var handle = $"brand{brand.Id}-{slug}";
        var familyId = await ResolveFamily(brand, ct);

        var claimKey = $"plan:{brand.Id}:{slug}";
        if (!await TryClaim(claimKey))
            throw new BillingException(409, "This plan is already being created.");
        try
        {
            Product product;
            try
            {
                var created = await _caller.Run("CreateProduct",
                    () => _maxio.Products.CreateProduct(new Req.Products.CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = req.Name!.Trim(),
                                Description = req.Name!.Trim(),
                                PriceInCents = (long)cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                Handle = handle
                            }
                        }
                    }, cancellationToken: ct),
                    (CreateProductError e) => MaxioCaller.Reason(e, e.TryGetErrorListResponse1(out var l) ? l : null));
                product = created.Product;
            }
            catch (BillingException ex) when (ex is UnknownOutcomeException || ex.MaxioStatus == 422)
            {
                // Re-read by the handle we set: a repeated/concurrent create, or an unknown outcome.
                var found = await ReadProductByHandle(handle, ct);
                if (found == null) throw;
                if (found.PriceInCents != (long)cents || found.ProductFamily?.Id != familyId)
                    throw new BillingException(409, $"A different plan with handle '{handle}' already exists.", ex.MaxioStatus, ex);
                product = found;
            }
            return ToPlan(product, brands.ToDictionary(b => b.Id, b => b.Brand));
        }
        finally
        {
            await ReleaseClaim(claimKey);
        }
    }

    private async Task<Product?> ReadProductByHandle(string handle, CancellationToken ct)
    {
        try
        {
            var r = await _caller.Call("ReadProductByHandle", () => _maxio.Products.ReadProductByHandle(
                new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct));
            return r.Product;
        }
        catch (BillingException e) when (e is not UnknownOutcomeException && e.MaxioStatus == 404)
        {
            return null;
        }
    }

    private static CatalogBrand ResolveBrand(CreatePlanRequest req, List<CatalogBrand> brands)
    {
        int? id = req.CatalogBrandId;
        string? name = null;
        if (req.Brand is { } b)
        {
            if (b.ValueKind == JsonValueKind.Number && b.TryGetInt32(out var n)) id = n;
            else if (b.ValueKind == JsonValueKind.String)
            {
                var s = b.GetString()!.Trim();
                if (int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n2) && brands.Any(x => x.Id == n2)) id = n2;
                else name = s;
            }
        }
        CatalogBrand? brand = id != null
            ? brands.FirstOrDefault(x => x.Id == id)
            : name != null ? brands.FirstOrDefault(x => string.Equals(x.Brand, name, StringComparison.OrdinalIgnoreCase)) : null;
        if (brand == null)
            throw new BillingException(id == null && name == null ? 400 : 422, "brand must be one of the brands in the shop's catalog.");
        return brand;
    }

    private async Task<int> ResolveFamily(CatalogBrand brand, CancellationToken ct)
    {
        var handle = $"brand-{brand.Id}";
        var found = await FindFamily(handle, ct);
        if (found != null) return found.Value;

        // Remedy: the brand's product family does not exist yet; create it.
        var claimKey = $"family:{brand.Id}";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (!await TryClaim(claimKey))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                found = await FindFamily(handle, ct);
                if (found != null) return found.Value;
                continue;
            }
            try
            {
                try
                {
                    var created = await _caller.Run("CreateProductFamily",
                        () => _maxio.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest
                            {
                                ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle }
                            }
                        }, cancellationToken: ct),
                        (CreateProductFamilyError e) => MaxioCaller.Reason(e, e.TryGetErrorListResponse1(out var l) ? l : null));
                    return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned no product family id.");
                }
                catch (BillingException ex) when (ex is UnknownOutcomeException || ex.MaxioStatus == 422)
                {
                    found = await FindFamily(handle, ct);
                    if (found != null) return found.Value;
                    throw;
                }
            }
            finally
            {
                await ReleaseClaim(claimKey);
            }
        }
        throw new BillingException(409, "The brand's product family is being created; try again shortly.");
    }

    private async Task<int?> FindFamily(string handle, CancellationToken ct)
    {
        var list = await _caller.Call("ListProductFamilies", () => _maxio.ProductFamilies.ListProductFamilies(
            new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
        return list.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        var dash = false;
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') { sb.Append(ch); dash = false; }
            else if (!dash && sb.Length > 0) { sb.Append('-'); dash = true; }
        }
        return sb.ToString().Trim('-');
    }

    // ------------------------------------------------- admin: currency prices

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken requestAborted)
    {
        var currency = req.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency)) throw new BillingException(400, "currency is required.");
        if (req.Price is null || req.Price < 0) throw new BillingException(400, "price (non-negative) is required.");
        if (req.Price != decimal.Truncate(req.Price.Value) || req.Price > int.MaxValue)
            throw new BillingException(400, "price must be a whole number of currency units.");
        var price = (int)req.Price.Value;

        using var budget = MaxioCaller.StartBudget(requestAborted);
        var ct = budget.Token;

        var product = await _caller.Call("ReadProduct", () => _maxio.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct));
        if (product.Product.ArchivedAt != null) throw new BillingException(409, "This plan is archived.");

        var site = await _caller.Call("ReadSite", () => _maxio.Sites.ReadSite(cancellationToken: ct));
        if (site.Site.NonPrimaryCurrencies?.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)) != true)
            throw new BillingException(422, $"Currency {currency} is not a configured non-primary currency of the site (configured: {string.Join(", ", site.Site.NonPrimaryCurrencies ?? [])}).");

        var pp = await DefaultPricePoint(planId, ct);
        if (pp.UseSiteExchangeRate == true)
            throw new BillingException(409, "This plan's default price point computes currency prices from the site exchange rate.");

        var existing = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        try
        {
            if (existing?.Id != null) await UpdatePrice(pp.Id!.Value, existing.Id.Value, price, ct);
            else
            {
                try { await CreatePrice(pp.Id!.Value, currency, price, ct); }
                catch (BillingException ex) when (ex is not UnknownOutcomeException && ex.MaxioStatus == 422)
                {
                    // Remedy: the price may already exist (just made by another request): find it and update once.
                    var again = await DefaultPricePoint(planId, ct);
                    var found = again.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                    if (found?.Id == null) throw;
                    await UpdatePrice(pp.Id!.Value, found.Id.Value, price, ct);
                }
            }
        }
        catch (UnknownOutcomeException ex)
        {
            // Settled below by reading the price back.
            _logger.LogWarning(ex, "Currency price write outcome unknown for plan {PlanId}", planId);
        }

        var after = await DefaultPricePoint(planId, ct);
        var now = after.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        if (now?.Price == null || Math.Abs(now.Price.Value - price) > 0.0001)
            throw new BillingException(409, "Maxio did not record the requested price (read-back mismatch).");
        return new CurrencyPriceDto(planId, currency, price);
    }

    private async Task<ProductPricePoint> DefaultPricePoint(int planId, CancellationToken ct)
    {
        for (var page = 1; page <= MaxPricePointPages; page++)
        {
            var r = await _caller.Call("ListProductPricePoints", () => _maxio.ProductPricePoints.ListProductPricePoints(
                new Req.ProductPricePoints.ListProductPricePointsRequest
                {
                    ProductId = ProductIdModel.Int(planId),
                    CurrencyPrices = true,
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: ct));
            var d = r.PricePoints.FirstOrDefault(p => p.Type == PricePointType.Default);
            if (d != null) return d;
            if (r.PricePoints.Count < PageSize) break;
        }
        throw new BillingException(422, "The plan's default price point was not found.");
    }

    private Task<CurrencyPricesResponse> CreatePrice(int pricePointId, string currency, int price, CancellationToken ct) =>
        _caller.Run("CreateProductCurrencyPrices",
            () => _maxio.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = price, Role = CurrencyPriceRole.Baseline }]
                }
            }, cancellationToken: ct),
            (CreateProductCurrencyPricesError e) => MaxioCaller.Reason(e, null));

    private Task<CurrencyPricesResponse> UpdatePrice(int pricePointId, int currencyPriceId, int price, CancellationToken ct) =>
        _caller.Run("UpdateProductCurrencyPrices",
            () => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = price }]
                }
            }, cancellationToken: ct),
            (UpdateProductCurrencyPricesError e) => MaxioCaller.Reason(e, null));

    // ------------------------------------------------- admin: next billing date

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? dateText, CancellationToken requestAborted)
    {
        if (!DateOnly.TryParseExact(dateText?.Length >= 10 ? dateText[..10] : dateText, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new BillingException(400, "date is required and must be YYYY-MM-DD.");

        using var budget = MaxioCaller.StartBudget(requestAborted);
        var ct = budget.Token;
        var sub = await ReadSub(id, ct);

        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing && sub.State != SubscriptionState.PastDue)
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' has no next billing date to set.");

        var offset = (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (date <= today) throw new BillingException(400, "The next billing date must be in the future.");

        var update = new UpdateSubscription();
        if (!string.IsNullOrWhiteSpace(sub.SnapDay))
        {
            // Calendar billing: the day of month is fixed by snap_day.
            if (date.Day == DateTime.DaysInMonth(date.Year, date.Month) && date.Day > 28) update = update with { SnapDay = SnapDay1.String("end") };
            else if (date.Day <= 28) update = update with { SnapDay = SnapDay1.Int(date.Day) };
            else throw new BillingException(422, "This subscription bills on a calendar day; that date cannot be expressed.");
        }
        else
        {
            update = update with { NextBillingAt = new DateTimeOffset(date.Year, date.Month, date.Day, 12, 0, 0, offset) };
        }

        try
        {
            await _caller.Run("UpdateSubscription",
                () => _maxio.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = update }
                }, cancellationToken: ct),
                (UpdateSubscriptionError e) => MaxioCaller.Reason(e, e.TryGetErrorListResponse1(out var l) ? l : null));
        }
        catch (UnknownOutcomeException ex)
        {
            _logger.LogWarning(ex, "Next billing date write outcome unknown for subscription {Id}", id);
        }

        // The answer carries no next_billing_at: read it back and require the date to match.
        var after = await ReadSub(id, ct);
        var next = after.NextAssessmentAt ?? after.CurrentPeriodEndsAt;
        if (next == null || DateOnly.FromDateTime(next.Value.DateTime) != date)
            throw new BillingException(409, "Maxio did not set the requested next billing date.");
        return await ToSubscriptionDto(after, ct);
    }
}
