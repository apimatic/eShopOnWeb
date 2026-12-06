using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;
using E = MaxioAdvancedBilling.Models.Enums;
using M = MaxioAdvancedBilling.Models;
using R = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed partial class BillingService
{
    // ------------------------------------------------------------------ usage for a day

    public Task<UsageDayResponse> UsageForDay(ClaimsPrincipal user, int id, string? date, CancellationToken ct) =>
        Bounded(async t =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                throw new BillingException(400, "date is required, formatted yyyy-MM-dd.");
            }

            await ReadOwned(user, id, t);

            var components = await Call("ListSubscriptionComponents", t, x => _client.SubscriptionComponents.ListSubscriptionComponents(
                new R.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: x));

            var response = new List<ComponentUsageDto>();
            var anyTruncated = false;
            foreach (var item in components)
            {
                var comp = item.Component;
                if (comp?.ComponentId == null || comp.Kind != E.ComponentKind.MeteredComponent) continue;

                decimal total = 0;
                var truncated = false;
                for (var page = 1; ; page++)
                {
                    if (page > MAX_PAGES)
                    {
                        truncated = true;
                        break;
                    }

                    var usages = await Call("ListUsages", t, x => _client.SubscriptionComponents.ListUsages(new R.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = comp.ComponentId.Value,
                        // each date is read as midnight; until is the next day, and rows are re-filtered by their own local date
                        SinceDate = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        UntilDate = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        Page = page,
                        PerPage = PAGE_SIZE,
                    }, cancellationToken: x));

                    foreach (var u in usages)
                    {
                        var usage = u.Usage;
                        if (usage?.CreatedAt is not { } created) continue;
                        if (DateOnly.FromDateTime(created.DateTime) != day) continue; // created.DateTime is local to its own offset
                        total += QuantityOf(usage.Quantity);
                    }

                    if (usages.Count < PAGE_SIZE) break;
                }

                anyTruncated |= truncated;
                response.Add(new ComponentUsageDto(comp.ComponentId.Value, comp.Name, comp.UnitName, total, truncated));
            }

            return new UsageDayResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), response.Sum(c => c.Quantity), anyTruncated, response);
        }, ct);

    private static decimal QuantityOf(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "The billing provider reported a usage quantity this app cannot read.");
    }

    // ------------------------------------------------------------------ staff: new plan

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    public Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct) =>
        Bounded(async t =>
        {
            if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
            if (request.MonthlyPrice is not > 0m || decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice.Value)
            {
                throw new BillingException(400, "monthlyPrice must be greater than zero with at most two decimals.");
            }
            if (request.CatalogBrandId == null) throw new BillingException(400, "catalogBrandId is required.");

            var brand = await _brands.GetByIdAsync(request.CatalogBrandId.Value, t);
            if (brand == null) throw new BillingException(400, $"Brand {request.CatalogBrandId} is not in the catalog.");

            var name = request.Name.Trim();
            var handle = $"eshop-{brand.Id}-{Slug(name)}";
            using var claim = Claim($"plan|{handle}");

            try
            {
                await Call("ReadProductByHandle", t, x => _client.Products.ReadProductByHandle(new R.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: x));
                throw new BillingException(409, $"A plan named '{name}' already exists for this brand.");
            }
            catch (BillingException ex) when (ex.MaxioStatus == 404)
            {
                // free to create
            }

            var familyId = await EnsureFamily(brand, t);
            var price = (long)(request.MonthlyPrice.Value * 100m);

            M.ProductResponse created;
            try
            {
                created = await SendCreateProduct(familyId, name, handle, price, t);
            }
            catch (BillingException ex) when (ex.MaxioStatus is 404 or 422)
            {
                // refused: the family the product depends on may be missing; make sure it exists, then send once more
                var again = await EnsureFamily(brand, t);
                if (again == familyId && ex.MaxioStatus != 404) throw;
                _logger.LogWarning("Maxio CreateProduct refused ({Status}); retrying once after ensuring the family", ex.MaxioStatus);
                created = await SendCreateProduct(again, name, handle, price, t);
            }

            var prod = created.Product ?? throw new BillingException(502, "CreateProduct: the answer carried no product.");
            return ToPlan(prod, brand.Id, new Dictionary<int, string> { [brand.Id] = brand.Brand });
        }, ct);

    private async Task<string> EnsureFamily(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FAMILY_HANDLE_PREFIX + brand.Id.ToString(CultureInfo.InvariantCulture);
        var found = await FindFamily(handle, ct);
        if (found != null) return found;

        try
        {
            var created = await Write("CreateProductFamily", ct, () => Call<M.ProductFamilyResponse, MaxioAdvancedBilling.Errors.CreateProductFamilyError>(
                "CreateProductFamily", ct,
                t => _client.ProductFamilies.CreateProductFamily(new R.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new M.CreateProductFamilyRequest
                    {
                        ProductFamily = new M.CreateProductFamily { Name = brand.Brand, Handle = handle },
                    },
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l) : null),
                async t =>
                {
                    var id = await FindFamily(handle, t);
                    return id == null ? null : new M.ProductFamilyResponse { ProductFamily = new M.ProductFamily { Id = int.Parse(id, CultureInfo.InvariantCulture), Handle = handle } };
                });
            return created.ProductFamily?.Id?.ToString(CultureInfo.InvariantCulture) ?? "handle:" + handle;
        }
        catch (BillingException ex) when (ex.MaxioStatus == 422)
        {
            // refused: handle taken, i.e. another request just made it; re-read it
            var again = await FindFamily(handle, ct);
            if (again != null) return again;
            throw;
        }
    }

    private async Task<string?> FindFamily(string handle, CancellationToken ct)
    {
        var all = await Call("ListProductFamilies", ct, t => _client.ProductFamilies.ListProductFamilies(new R.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t));
        var family = all.FirstOrDefault(f => f.ProductFamily?.Handle == handle && f.ProductFamily.ArchivedAt == null);
        return family?.ProductFamily?.Id?.ToString(CultureInfo.InvariantCulture);
    }

    private Task<M.ProductResponse> SendCreateProduct(string familyId, string name, string handle, long priceInCents, CancellationToken ct) =>
        Write("CreateProduct", ct, () => Call<M.ProductResponse, MaxioAdvancedBilling.Errors.CreateProductError>(
            "CreateProduct", ct,
            t => _client.Products.CreateProduct(new R.Products.CreateProductRequest
            {
                ProductFamilyId = familyId,
                Body = new M.CreateOrUpdateProductRequest
                {
                    Product = new M.CreateOrUpdateProduct
                    {
                        Name = name,
                        Description = name,
                        Handle = handle,
                        PriceInCents = priceInCents,
                        Interval = 1,
                        IntervalUnit = E.IntervalUnit.Month,
                    },
                },
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l) : null),
            async t =>
            {
                try
                {
                    return await Call("ReadProductByHandle", t, x => _client.Products.ReadProductByHandle(new R.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: x));
                }
                catch (BillingException ex) when (ex.MaxioStatus == 404)
                {
                    return null;
                }
            });

    // ------------------------------------------------------------------ staff: price in another currency

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CreateCurrencyPriceRequest request, CancellationToken ct) =>
        Bounded(async t =>
        {
            var currency = request.Currency?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(currency)) throw new BillingException(400, "currency is required.");
            if (request.Price is not > 0m) throw new BillingException(400, "price must be greater than zero.");
            if (decimal.Truncate(request.Price.Value) != request.Price.Value)
            {
                throw new BillingException(400, "price must be a whole number of currency units.");
            }

            var plans = await LoadPlans(t);
            if (plans.Plans.All(p => p.Id != planId)) throw new BillingException(404, $"Plan {planId} is not offered.");

            var site = await Call("ReadSite", t, x => _client.Sites.ReadSite(cancellationToken: x));
            if (site.Site.NonPrimaryCurrencies?.Contains(currency) != true)
            {
                throw new BillingException(400, $"{currency} is not a secondary currency of the billing site.");
            }

            var product = await Call("ReadProduct", t, x => _client.Products.ReadProduct(new R.Products.ReadProductRequest { ProductId = planId }, cancellationToken: x));
            var pricePointId = product.Product?.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");

            using var claim = Claim($"currency|{planId}|{currency}");
            var point = await ReadPricePoint(planId, pricePointId, t);
            var existing = point.PricePoint?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

            var amount = (int)request.Price.Value;
            if (existing?.Id is { } existingId)
            {
                await Write("UpdateProductCurrencyPrices", t,
                    () => Call<M.CurrencyPricesResponse, MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError>(
                        "UpdateProductCurrencyPrices", t,
                        x => _client.ProductPricePoints.UpdateProductCurrencyPrices(new R.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new M.UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new M.UpdateCurrencyPrice { Id = existingId, Price = amount }],
                            },
                        }, cancellationToken: x),
                        e => e.TryGetErrorArrayMapResponse1(out var m) ? System.Text.Json.JsonSerializer.Serialize(m) : null),
                    x => SettleCurrency(planId, pricePointId, currency, amount, x));
            }
            else
            {
                await Write("CreateProductCurrencyPrices", t,
                    () => Call<M.CurrencyPricesResponse, MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(
                        "CreateProductCurrencyPrices", t,
                        x => _client.ProductPricePoints.CreateProductCurrencyPrices(new R.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new M.CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = [new M.CreateProductCurrencyPrice { Currency = currency, Price = amount, Role = E.CurrencyPriceRole.Baseline }],
                            },
                        }, cancellationToken: x),
                        e => e.TryGetErrorArrayMapResponse1(out var m) ? System.Text.Json.JsonSerializer.Serialize(m) : null),
                    x => SettleCurrency(planId, pricePointId, currency, amount, x));
            }

            var read = await ReadPricePoint(planId, pricePointId, t);
            var stored = read.PricePoint?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (stored?.Price == null || (decimal)stored.Price.Value != amount)
            {
                throw new BillingException(502, $"The billing provider stored {stored?.Price} {currency} instead of {amount}.");
            }
            return new CurrencyPriceDto(planId, currency, (decimal)stored.Price.Value);
        }, ct);

    private Task<M.ProductPricePointResponse> ReadPricePoint(int productId, int pricePointId, CancellationToken ct) =>
        Call("ReadProductPricePoint", ct, t => _client.ProductPricePoints.ReadProductPricePoint(new R.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = productId,
            PricePointId = pricePointId,
            CurrencyPrices = true,
        }, cancellationToken: t));

    private async Task<M.CurrencyPricesResponse?> SettleCurrency(int productId, int pricePointId, string currency, int amount, CancellationToken ct)
    {
        var point = await ReadPricePoint(productId, pricePointId, ct);
        var c = point.PricePoint?.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase));
        return c?.Price is { } p && (decimal)p == amount ? new M.CurrencyPricesResponse { CurrencyPrices = [c] } : null;
    }

    // ------------------------------------------------------------------ staff: next billing date

    public Task<NextBillingDateDto> SetNextBillingDate(int id, string? date, CancellationToken ct) =>
        Bounded(async t =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                throw new BillingException(400, "date is required, formatted yyyy-MM-dd.");
            }
            if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            {
                throw new BillingException(400, "The next billing date must be in the future.");
            }

            M.Subscription sub;
            try
            {
                sub = await ReadSubscription(id, t);
            }
            catch (BillingException ex) when (ex.MaxioStatus == 404)
            {
                throw new BillingException(404, "Subscription not found.");
            }
            if (Is(sub, E.SubscriptionState.Canceled) || Is(sub, E.SubscriptionState.OnHold) || Is(sub, E.SubscriptionState.Expired) || Is(sub, E.SubscriptionState.Unpaid))
            {
                throw new BillingException(409, $"A {sub.State!.Value} subscription is not billed; restart or resume it first.");
            }

            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            await Write("UpdateSubscription", t,
                () => Call<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                    "UpdateSubscription", t,
                    x => _client.Subscriptions.UpdateSubscription(new R.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { NextBillingAt = at } },
                    }, cancellationToken: x),
                    e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l) : null),
                async x =>
                {
                    var s = await ReadSubscription(id, x);
                    return BillsOn(s, day) ? new M.SubscriptionResponse { Subscription = s } : null;
                });

            var after = await ReadSubscription(id, t);
            if (!BillsOn(after, day))
            {
                throw new BillingException(502, "The new billing date could not be confirmed with the billing provider.");
            }
            return new NextBillingDateDto(id, after.State?.Value ?? "unknown", after.NextAssessmentAt ?? after.CurrentPeriodEndsAt);
        }, ct);

    private static bool BillsOn(M.Subscription s, DateOnly day) =>
        (s.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.DateTime) == day)
        || (s.CurrentPeriodEndsAt is { } c && DateOnly.FromDateTime(c.DateTime) == day);
}
