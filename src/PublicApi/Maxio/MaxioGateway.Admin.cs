using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

// Staff operations: new plans, currency prices, next billing date.
public partial class MaxioGateway
{
    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0) throw new MaxioException(400, "monthlyPrice must be greater than zero.");
        if (brandId is null) throw new MaxioException(400, "brandId is required.");
        var cents = monthlyPrice.Value * 100m;
        if (cents != decimal.Truncate(cents) || cents > long.MaxValue)
            throw new MaxioException(400, "monthlyPrice must have at most 2 decimal places.");

        // The brand must be one in the shop's catalog.
        var brand = await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == brandId.Value, ct);
        if (brand is null) throw new MaxioException(404, $"Unknown brand {brandId}.");

        var slug = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0) throw new MaxioException(400, "name must contain letters or digits.");
        var handle = $"{brand.Id}-{slug}";
        var familyHandle = BrandFamilyPrefix + brand.Id.ToString(CultureInfo.InvariantCulture);

        using var budget = Budget(ct);
        var claimKey = $"plan:{handle}";
        if (!await TryClaimAsync(claimKey, ct)) throw new MaxioException(409, "This plan is already being created.");
        var unknown = false;
        try
        {
            if (await ProductExistsAsync(handle, budget.Token))
                throw new MaxioException(409, $"A plan with handle '{handle}' already exists.");

            await EnsureFamilyAsync(familyHandle, brand.Brand, budget.Token, ct);

            var created = await Call(t => _client.Products.CreateProduct(
                new Req.Products.CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = name.Trim(),
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month
                        }
                    }
                }, cancellationToken: t), budget.Token, reconcile: async t =>
                {
                    try { return await _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t); }
                    catch (ApiException<RawError> e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }
                });

            var p = created.Product;
            return new PlanDto
            {
                Id = (int)(p?.Id ?? 0),
                Handle = p?.Handle ?? handle,
                Name = p?.Name ?? name.Trim(),
                Description = p?.Description,
                MonthlyPrice = (p?.PriceInCents ?? (long)cents) / 100m,
                BrandId = brand.Id
            };
        }
        catch (MaxioException e) when (e.OutcomeUnknown) { unknown = true; throw; }
        finally
        {
            if (!unknown) await ReleaseClaimAsync(claimKey);
        }
    }

    private async Task<bool> ProductExistsAsync(string handle, CancellationToken budgetToken)
    {
        try
        {
            await Call(t => _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), budgetToken);
            return true;
        }
        catch (MaxioException e) when (e.StatusCode == 404) { return false; }
    }

    private async Task EnsureFamilyAsync(string familyHandle, string brandName, CancellationToken budgetToken, CancellationToken ct)
    {
        async Task<bool> ExistsAsync() =>
            (await Call(t => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t), budgetToken))
                .Any(f => f.ProductFamily?.Handle == familyHandle);

        if (await ExistsAsync()) return;
        var claimKey = $"family:{familyHandle}";
        if (!await TryClaimAsync(claimKey, ct))
        {
            if (await ExistsAsync()) return;   // someone else just made it: use theirs
            throw new MaxioException(409, "The brand's plan family is being created; try again.");
        }
        var unknown = false;
        try
        {
            await Call(t => _client.ProductFamilies.CreateProductFamily(
                new Req.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brandName, Handle = familyHandle }
                    }
                }, cancellationToken: t), budgetToken, reconcile: async t =>
                    (await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t))
                        .Where(f => f.ProductFamily?.Handle == familyHandle)
                        .Select(f => new ProductFamilyResponse { ProductFamily = f.ProductFamily })
                        .FirstOrDefault());
        }
        catch (MaxioException e) when (e.OutcomeUnknown) { unknown = true; throw; }
        finally
        {
            if (!unknown) await ReleaseClaimAsync(claimKey);
        }
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new MaxioException(400, "currency must be a 3-letter currency code.");
        if (price is null || price <= 0) throw new MaxioException(400, "price must be greater than zero.");
        if (price != decimal.Truncate(price.Value) || price > int.MaxValue)
            throw new MaxioException(400, "price must be a whole amount (Maxio currency prices are whole numbers).");
        var code = currency.Trim().ToUpperInvariant();

        // The plan must be one the shop offers, not merely a product that exists.
        await ResolveOfferedPlanAsync(p => p.Id == planId, planId.ToString(CultureInfo.InvariantCulture), ct);

        using var budget = Budget(ct);
        var site = await Call(t => _client.Sites.ReadSite(cancellationToken: t), budget.Token);
        var allowed = site.Site?.NonPrimaryCurrencies ?? new List<string>();
        if (!allowed.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new MaxioException(422, $"{code} is not an additional currency enabled on the billing site.");

        var product = (await Call(t => _client.Products.ReadProduct(
            new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t), budget.Token)).Product;
        var pricePointId = product?.DefaultProductPricePointId;
        if (pricePointId is null) throw new MaxioException(422, "The plan has no default price point.");

        var claimKey = $"currency:{pricePointId}:{code}";
        if (!await TryClaimAsync(claimKey, ct)) throw new MaxioException(409, "This currency price is already being added.");
        var unknown = false;
        try
        {
            var response = await Call(t => _client.ProductPricePoints.CreateProductCurrencyPrices(
                new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = (int)pricePointId.Value,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new() { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, cancellationToken: t), budget.Token, reconcile: async t =>
                {
                    var pp = await _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
                    {
                        ProductId = planId,
                        PricePointId = (int)pricePointId.Value,
                        CurrencyPrices = true
                    }, cancellationToken: t);
                    var found = pp.PricePoint?.CurrencyPrices?.Where(c => c.Currency == code).ToList();
                    return found is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = found } : null;
                });

            var created = response.CurrencyPrices.FirstOrDefault(c => c.Currency == code);
            return new CurrencyPriceDto
            {
                PlanId = planId,
                Currency = code,
                Price = (decimal)(created?.Price ?? (double)price.Value),
                FormattedPrice = created?.FormattedPrice
            };
        }
        catch (MaxioException e) when (e.OutcomeUnknown) { unknown = true; throw; }
        catch (MaxioException e) when (e.StatusCode == 422)
        {
            throw new MaxioException(409, e.Message, e);   // a price in that currency already exists, or Maxio refused the role
        }
        finally
        {
            if (!unknown) await ReleaseClaimAsync(claimKey);
        }
    }

    public async Task SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct)
    {
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow)) throw new MaxioException(400, "date must be in the future.");

        using var budget = Budget(ct);
        var read = (await Call(t => _client.Subscriptions.ReadSubscription(
            new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), budget.Token)).Subscription;
        if (read is null) throw new MaxioException(404, "Subscription not found.");

        // Only subscriptions to plans the shop offers are managed here.
        var (plans, _) = await ListPlansAsync(ct);
        if (!plans.Any(p => p.Handle == read.Product?.Handle)) throw new MaxioException(404, "Subscription not found.");

        var s = read.State;
        if (!(s == SubscriptionState.Active || s == SubscriptionState.Trialing || s == SubscriptionState.PastDue || s == SubscriptionState.SoftFailure))
            throw new MaxioException(409, "The next billing date can only be set on an active subscription.");

        // Noon in the site's own offset (from the current period end), so the site-local date is the requested one.
        var offset = read.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);

        var response = await Call(t => _client.Subscriptions.UpdateSubscription(
            new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: t), budget.Token, reconcile: async t =>
        {
            var reread = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
            return reread.Subscription?.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == date
                ? new SubscriptionResponse { Subscription = reread.Subscription } : null;
        });

        var ends = response.Subscription?.CurrentPeriodEndsAt;
        if (ends is null || DateOnly.FromDateTime(ends.Value.DateTime) != date)
            throw new MaxioException(422, "Maxio did not set the requested next billing date.");
    }
}
