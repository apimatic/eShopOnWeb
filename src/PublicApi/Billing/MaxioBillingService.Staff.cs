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
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed partial class MaxioBillingService
{
    // ------------------------------------------------------------------ feature 7: usage for a day

    public Task<DailyUsageResponse> UsageForDay(string userName, int subscriptionId, string? date, Guid correlationId, CancellationToken requestAborted) =>
        Budgeted(async ct =>
        {
            if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required and must be a calendar date in the form YYYY-MM-DD.");

            await LoadOwned(subscriptionId, userName, ct);

            var components = await Send(t => _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct);

            // Maxio takes each date as midnight, so until_date is the day after the day wanted.
            var since = new DateTimeOffset(day, TimeSpan.Zero);
            var until = since.AddDays(1);

            var response = new DailyUsageResponse(correlationId) { SubscriptionId = subscriptionId, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            foreach (var c in components.Select(x => x.Component).Where(x => x != null && x.ComponentId != null && x.ArchivedAt == null))
            {
                // Usages exist only for metered and prepaid usage components.
                if (c!.Kind != ComponentKind.MeteredComponent && c.Kind != ComponentKind.PrepaidUsageComponent) continue;
                var dto = new UsageComponentDto { ComponentId = c.ComponentId!.Value, Name = c.Name, UnitName = c.UnitName };
                var page = 1;
                while (true)
                {
                    if (page > MAX_PAGES) { dto.Truncated = true; response.Truncated = true; break; }
                    var p = page;
                    var usages = await Send(t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = subscriptionId,
                        ComponentId = c.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = PER_PAGE,
                    }, cancellationToken: t), ct);
                    if (usages.Count == 0) break;
                    foreach (var u in usages)
                    {
                        var q = u.Usage.Quantity;
                        if (q == null) continue;
                        if (q.TryGetInt(out var i)) dto.Quantity += i;
                        else if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) dto.Quantity += d;
                    }
                    page++;
                }
                response.Components.Add(dto);
            }
            return response;
        }, requestAborted);

    // ------------------------------------------------------------------ feature 8: new plans

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    public Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken requestAborted) => Budgeted(async ct =>
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.Price == null) throw new BillingException(400, "price (monthly) is required.");
        if (request.Price < 0) throw new BillingException(400, "price must not be negative.");
        var slug = Slug(request.Name);
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var cents = Math.Round(request.Price.Value * 100m, MidpointRounding.AwayFromZero);
        if (cents > long.MaxValue / 2) throw new BillingException(400, "price is too large.");

        // The brand must be one in the shop's catalog.
        var brands = await BrandsById(ct);
        CatalogBrand? brand = null;
        if (request.BrandId != null) brands.TryGetValue(request.BrandId.Value, out brand);
        else if (!string.IsNullOrWhiteSpace(request.Brand))
        {
            var text = request.Brand.Trim();
            brand = int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var bid) && brands.TryGetValue(bid, out var byId)
                ? byId
                : brands.Values.FirstOrDefault(b => string.Equals(b.Brand, text, StringComparison.OrdinalIgnoreCase));
        }
        else throw new BillingException(400, "brandId (or brand) is required.");
        if (brand == null) throw new BillingException(404, "That brand is not in the shop's catalog.");

        var familyId = await EnsureFamily(brand, ct);
        var handle = $"{FamilyHandleFor(brand.Id)}-{slug}";
        if (handle.Length > 80) handle = handle[..80].TrimEnd('-');

        return await Claimed("plan", handle, "A plan with this name for this brand is being created.", async () =>
        {
            async Task<Product?> FindProduct()
            {
                var page = 1;
                while (page <= MAX_PAGES)
                {
                    var p = page;
                    var list = await SendA<IReadOnlyList<ProductResponse>, MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>(
                        t => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture), Page = p, PerPage = PER_PAGE,
                        }, cancellationToken: t), e => e.TryGetString(out var s) ? s : null, ct);
                    if (list.Count == 0) return null;
                    var hit = list.Select(x => x.Product).FirstOrDefault(x => x.Handle == handle);
                    if (hit != null) return hit;
                    page++;
                }
                return null;
            }

            if (await FindProduct() != null) throw new BillingException(409, "A plan with this name already exists for this brand.");

            Product created;
            try
            {
                created = (await SendA<ProductResponse, MaxioAdvancedBilling.Errors.CreateProductError>(
                    t => _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = request.Name.Trim(),
                                Description = request.Name.Trim(),
                                Handle = handle,
                                PriceInCents = (long)cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                            },
                        },
                    }, cancellationToken: t), e => Errs(e.TryGetErrorListResponse1(out var l) ? l : null), ct)).Product;
            }
            catch (MaxioUnreachableException)
            {
                // Outcome unknown: look the product up by the handle we sent.
                var found = await FindProduct();
                if (found == null) throw new BillingException(503, "The plan was not created; please try again.");
                created = found;
            }
            return ToDto(new PlanRef(created, brand));
        }, ct);
    }, requestAborted);

    /// <summary>Finds or creates the Maxio product family that stands for a catalog brand.</summary>
    private async Task<int> EnsureFamily(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FamilyHandleFor(brand.Id);

        async Task<int?> Find()
        {
            var families = await Send(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
        }

        var existing = await Find();
        if (existing != null) return existing.Value;

        if (!await TryClaim("family", handle, ct))
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                var other = await Find();
                if (other != null) return other.Value;
            }
            throw new BillingException(409, "The brand's plan family is being created; try again shortly.");
        }

        try
        {
            try
            {
                var created = await SendA<ProductFamilyResponse, MaxioAdvancedBilling.Errors.CreateProductFamilyError>(
                    t => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle },
                        },
                    }, cancellationToken: t), e => Errs(e.TryGetErrorListResponse1(out var l) ? l : null), ct);
                return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing provider returned no product family.");
            }
            catch (Exception ex) when (ex is MaxioUnreachableException || (ex is BillingException b && b.Status == 422))
            {
                // Unknown outcome, or the handle was already taken: re-list and reuse what exists.
                var found = await Find();
                if (found != null) return found.Value;
                throw;
            }
        }
        finally
        {
            await ReleaseClaim("family", handle);
        }
    }

    // ------------------------------------------------------------------ feature 9: price in another currency

    public Task<PlanDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken requestAborted) => Budgeted(async ct =>
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter currency code.");
        if (price == null || price < 0) throw new BillingException(400, "price is required and must not be negative.");
        var code = currency.Trim().ToUpperInvariant();

        // The plan must be one the plan list offers.
        var (plans, truncated) = await ResolvePlans(ct);
        var plan = plans.FirstOrDefault(p => p.Product.Id == planId);
        if (plan == null)
            throw new BillingException(truncated ? 503 : 404, "No such plan.");

        // The primary currency already carries the plan's own price; Maxio refuses currencies the site does not define.
        var site = (await Send(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"{code} is the site's primary currency; the plan's own price is already in it.");

        var (point, existing) = await DefaultPricePoint(planId, ct);
        if (point?.Id == null) throw new BillingException(502, "The plan has no default price point.");
        if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
            throw new BillingException(409, "This plan has trial or setup pricing; its currency prices need more than one price.");

        return await Claimed("currency", $"{point.Id}|{code}", "A price in this currency is being set for the plan.", async () =>
        {
            var already = existing.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            var pointId = point.Id.Value;
            var rounded = Math.Round(price.Value, 2, MidpointRounding.AwayFromZero);

            async Task Write()
            {
                if (already?.Id != null)
                {
                    await SendA<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError>(
                        t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = already.Id.Value, Price = (double)rounded } },
                            },
                        }, cancellationToken: t), e => Errs(e.TryGetErrorArrayMapResponse1(out var l) ? l : null), ct);
                    return;
                }
                await SendA<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(
                    t => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<CreateProductCurrencyPrice>
                            {
                                new() { Currency = code, Price = (int)Math.Round(rounded, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline },
                            },
                        },
                    }, cancellationToken: t), e => Errs(e.TryGetErrorArrayMapResponse1(out var l) ? l : null), ct);
            }

            try { await Write(); }
            catch (MaxioUnreachableException)
            {
                // Outcome unknown: re-read the price point's currency prices.
                var (_, now) = await DefaultPricePoint(planId, ct);
                if (!now.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)))
                    throw new BillingException(503, "The currency price was not set; please try again.");
            }

            // A fractional price cannot be sent on create (whole numbers only): set the exact value afterwards.
            var (_, after) = await DefaultPricePoint(planId, ct);
            var set = after.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            if (set?.Id != null && set.Price != null && Math.Abs((decimal)set.Price.Value - rounded) > 0.0001m && already == null)
            {
                await SendA<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError>(
                    t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = set.Id.Value, Price = (double)rounded } },
                        },
                    }, cancellationToken: t), e => Errs(e.TryGetErrorArrayMapResponse1(out var l) ? l : null), ct);
                (_, after) = await DefaultPricePoint(planId, ct);
            }
            return ToDto(plan, after);
        }, ct);
    }, requestAborted);

    // ------------------------------------------------------------------ feature 10: next billing date

    public Task<NextBillingDateResponse> SetNextBillingDate(int subscriptionId, string? date, Guid correlationId, CancellationToken requestAborted) =>
        Budgeted(async ct =>
        {
            if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required and must be a real calendar date in the form YYYY-MM-DD.");
            if (day.Date <= DateTime.UtcNow.Date)
                throw new BillingException(400, "The next billing date must be in the future.");

            var current = await ReadSub(subscriptionId, ct);
            if (Is(current, SubscriptionState.Canceled, SubscriptionState.Expired))
                throw new BillingException(409, "A canceled subscription is not billed; restart it first.");

            // Noon in the subscription's own site offset, so the site-local date is the date asked for.
            var offset = current.CurrentPeriodEndsAt?.Offset ?? current.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
            var at = new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, offset);

            return await Claimed("sub-op", subscriptionId.ToString(CultureInfo.InvariantCulture),
                "Another change to this subscription is in progress.", async () =>
            {
                try
                {
                    await SendA<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                        c => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                        }, cancellationToken: c), e => Errs(e.TryGetErrorListResponse1(out var l) ? l : null), ct);
                }
                catch (MaxioUnreachableException) { /* settled by the re-read below */ }

                // The update's response carries no next_billing_at: read the subscription back to confirm.
                var after = await ReadSub(subscriptionId, ct);
                if (after.CurrentPeriodEndsAt == null || after.CurrentPeriodEndsAt.Value.Date != day.Date)
                    throw new BillingException(503, "The billing provider did not confirm the new billing date; please retry.");
                return new NextBillingDateResponse(correlationId) { SubscriptionId = subscriptionId, NextBillingAt = after.CurrentPeriodEndsAt };
            }, ct);
        }, requestAborted);
}
