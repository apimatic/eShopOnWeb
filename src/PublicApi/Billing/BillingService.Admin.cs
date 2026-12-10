using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class BillingService
{
    // ---------------------------------------------------------------- usage

    public Task<UsageForDayResponse> UsageForDayAsync(string user, int id, string? date, CancellationToken ct) => Bounded(async ct =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date must be a valid date in the form YYYY-MM-DD.");

        var sub = await ReadOwnedAsync(user, id, ct);
        var offset = SiteOffset(sub);
        if (day.Date > DateTimeOffset.UtcNow.ToOffset(offset).Date)
            throw BillingException.BadRequest("date cannot be in the future.");

        var components = await Invoke(c => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c), null, null, ct);

        // since/until are read as midnight and inclusive; ask for a window around the day and keep the day locally.
        var since = new DateTimeOffset(DateTime.SpecifyKind(day.Date.AddDays(-1), DateTimeKind.Unspecified), offset);
        var until = new DateTimeOffset(DateTime.SpecifyKind(day.Date.AddDays(1), DateTimeKind.Unspecified), offset);

        var response = new UsageForDayResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        foreach (var item in components)
        {
            var comp = item.Component;
            if (comp?.ComponentId is not int componentId || comp.Kind != ComponentKind.MeteredComponent) continue;

            decimal total = 0;
            for (var page = 1; ; page++)
            {
                var p = page;
                var usages = await Invoke(c => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PerPage
                }, cancellationToken: c), null, null, ct);

                foreach (var u in usages)
                {
                    var usage = u.Usage;
                    if (usage?.CreatedAt is not { } created || created.ToOffset(offset).Date != day.Date) continue;
                    total += QuantityOf(usage);
                }

                if (usages.Count < PerPage) break;
                if (page >= MaxPages) { response.Truncated = true; break; }
            }

            response.Components.Add(new UsageLineDto
            {
                ComponentId = componentId,
                ComponentName = comp.Name,
                UnitName = comp.UnitName,
                Quantity = total
            });
        }
        return response;
    }, ct);

    private static string? DescribeMap(IReadOnlyDictionary<string, System.Text.Json.JsonElement>? errors) =>
        errors == null ? null : string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value}"));

    private static decimal QuantityOf(Usage usage)
    {
        var q = usage.Quantity;
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "Maxio returned a usage quantity this service cannot read.");
    }

    // ----------------------------------------------------------- admin: plans

    public Task<PlanResponse> CreatePlanAsync(string admin, string? name, decimal monthlyPrice, int brandId, CancellationToken ct) => Bounded(async ct =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw BillingException.BadRequest("name is required.");
        if (monthlyPrice < 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
            throw BillingException.BadRequest("monthlyPrice must not be negative and has at most 2 decimals.");
        var handle = Slug(name);
        if (handle.Length == 0) throw BillingException.BadRequest("name must contain letters or digits.");

        var brand = await _brands.GetByIdAsync(brandId, ct);
        if (brand == null) throw BillingException.NotFound($"There is no catalog brand with id {brandId}.");

        var family = await EnsureFamilyAsync(admin, brand, ct);

        var claimKey = $"plan:{handle}";
        if (!await _claims.TryClaimAsync(claimKey, admin, Guid.NewGuid().ToString("N"), ct))
            throw BillingException.Conflict("A plan with this name exists or is being created.");

        var ok = false;
        try
        {
            var created = await Invoke(c => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = family.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            Handle = handle,
                            PriceInCents = (long)decimal.Round(monthlyPrice * 100, 0, MidpointRounding.AwayFromZero),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month
                        }
                    }
                }, NoRetry, c),
                DescribeErrorList<CreateProductError>(e => e.TryGetErrorListResponse1(out var v) ? v.Errors : null),
                c => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c)!, ct);
            ok = true;
            return new PlanResponse { Plan = ToPlan(created.Product) };
        }
        finally
        {
            if (!ok) await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }, ct);

    private async Task<int> EnsureFamilyAsync(string admin, CatalogBrand brand, CancellationToken ct)
    {
        var handle = BrandFamilyPrefix + brand.Id.ToString(CultureInfo.InvariantCulture);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var families = await Invoke(c => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c), null, null, ct);
            var found = families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle && f.ArchivedAt == null);
            if (found?.Id is int id) return id;

            var claimKey = $"family:{brand.Id}";
            if (await _claims.TryClaimAsync(claimKey, admin, Guid.NewGuid().ToString("N"), ct))
            {
                try
                {
                    var created = await Invoke(c => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } }
                        }, NoRetry, c),
                        DescribeErrorList<CreateProductFamilyError>(e => e.TryGetErrorListResponse1(out var v) ? v.Errors : null),
                        async c =>
                        {
                            var list = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c);
                            return list.FirstOrDefault(f => f.ProductFamily?.Handle == handle);
                        }, ct);
                    if (created.ProductFamily?.Id is int newId) return newId;
                }
                finally
                {
                    await _claims.ReleaseAsync(claimKey, CancellationToken.None);
                }
            }
            else
            {
                await Task.Delay(500, ct); // somebody else is creating it; look again
            }
        }
        throw BillingException.Conflict("The brand is being set up by another request; try again.");
    }

    public Task<CurrencyPriceResponse> SetCurrencyPriceAsync(string admin, int planId, string? currency, decimal price, CancellationToken ct) => Bounded(async ct =>
    {
        currency = currency?.Trim().ToUpperInvariant();
        if (currency == null || !Regex.IsMatch(currency, "^[A-Z]{3}$")) throw BillingException.BadRequest("currency must be a 3 letter ISO 4217 code.");
        if (price < 0) throw BillingException.BadRequest("price must not be negative.");
        var code = currency;

        var product = (await Invoke(c => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: c), null, null, ct)).Product;
        if (product.ArchivedAt != null || product.ProductFamily?.Handle?.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal) != true)
            throw BillingException.NotFound($"There is no plan with id {planId}.");
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(502, "The plan has no default price point.");

        var claimKey = $"currency:{planId}:{code}";
        if (!await _claims.TryLockAsync(claimKey, admin, LockMaxAge, ct))
            throw BillingException.Conflict("A price update for this plan and currency is in progress.");
        try
        {
            var point = await Invoke(c => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: c), null, null, ct);
            var existing = point.PricePoint.CurrencyPrices?.FirstOrDefault(p => p.Currency == code);

            async Task<CurrencyPricesResponse?> Reread(CancellationToken c)
            {
                var p = await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                    { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: c);
                var cp = p.PricePoint.CurrencyPrices?.FirstOrDefault(x => x.Currency == code);
                return cp != null && (decimal?)cp.Price == price
                    ? new CurrencyPricesResponse { CurrencyPrices = new[] { cp } } : null;
            }

            Func<Exception, string?> describe = ex => ex switch
            {
                ApiException<CreateProductCurrencyPricesError> a when a.Error.TryGetErrorArrayMapResponse1(out var v) => DescribeMap(v.Errors),
                ApiException<UpdateProductCurrencyPricesError> a when a.Error.TryGetErrorArrayMapResponse1(out var v) => DescribeMap(v.Errors),
                _ => null
            };

            int? currencyPriceId = existing?.Id;
            if (currencyPriceId == null)
            {
                // creating takes a whole number; a fraction is set by the update that follows
                var created = await Invoke(c => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                new CreateProductCurrencyPrice
                                {
                                    Currency = code,
                                    Price = (int)decimal.Round(price, 0, MidpointRounding.AwayFromZero),
                                    Role = CurrencyPriceRole.Baseline
                                }
                            }
                        }
                    }, NoRetry, c), describe, Reread, ct);
                currencyPriceId = created.CurrencyPrices.FirstOrDefault(x => x.Currency == code)?.Id
                    ?? throw new BillingException(502, "Maxio did not return the new currency price.");
            }

            var id = currencyPriceId.Value;
            var updated = await Invoke(c => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = id, Price = (double)price } }
                    }
                }, NoRetry, c), describe, Reread, ct);

            var result = updated.CurrencyPrices.FirstOrDefault(x => x.Id == id);
            return new CurrencyPriceResponse
            {
                PlanId = planId,
                Currency = code,
                Price = result?.Price is double d ? (decimal)d : price
            };
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }, ct);

    // -------------------------------------------------- admin: next billing date

    public Task<SubscriptionPageResponse> SetNextBillingDateAsync(string admin, int id, string? date, CancellationToken ct) => Bounded(async ct =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date must be a valid date in the form YYYY-MM-DD.");

        var sub = await ReadAnyAsync(id, ct);
        var offset = SiteOffset(sub);
        if (day.Date <= DateTimeOffset.UtcNow.ToOffset(offset).Date)
            throw BillingException.BadRequest("date must be in the future.");

        var key = $"sub:{id}";
        if (!await _claims.TryLockAsync(key, admin, LockMaxAge, ct))
            throw BillingException.Conflict("Another change to this subscription is in progress.");
        try
        {
            sub = await ReadAnyAsync(id, ct);
            if (State(sub) is not ("active" or "trialing"))
                throw BillingException.Conflict($"A subscription that is {State(sub)} is not billed on any date.");

            var target = new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, offset);
            bool Landed(Subscription? s) =>
                s != null && (s.NextAssessmentAt ?? s.CurrentPeriodEndsAt) is { } at && at.ToOffset(offset).Date == day.Date;

            await Invoke(c => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, NoRetry, c),
                DescribeErrorList<UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var v) ? v.Errors : null),
                Reread(id, Landed), ct);

            var fresh = await ReadAnyAsync(id, ct);
            if (!Landed(fresh))
                throw new BillingException(502, "Maxio accepted the change but the subscription's next billing date is not the requested date.");
            return await BuildPageAsync(fresh, ct);
        }
        finally
        {
            await _claims.ReleaseAsync(key, CancellationToken.None);
        }
    }, ct);
}
