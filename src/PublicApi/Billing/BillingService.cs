using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio calls of the application. Every public method is one budgeted unit of work
/// (<see cref="Run{T}"/>) that translates SDK failures into <see cref="BillingException"/>.
/// </summary>
public class BillingService
{
    private const int PAGE_SIZE = 200;
    private const int MAX_PLAN_PAGES = 20;
    private const int MAX_USAGE_PAGES = 50;
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan _claimExpiry = TimeSpan.FromMinutes(5);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> log)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _log = log;
    }

    // ------------------------------------------------------------------ plans

    public Task<ListPlansResponse> ListPlansAsync(CancellationToken ct) =>
        Run(async t =>
        {
            var (products, truncated) = await LoadPlans(t);
            return new ListPlansResponse { Plans = products.Select(ToPlanDto).ToList(), Truncated = truncated };
        }, ct);

    // ---------------------------------------------------------- subscriptions

    public Task<SubscriptionDto> SubscribeAsync(string shopper, string? planHandle, CancellationToken ct) =>
        Run(async t =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new BillingException(400, "planHandle is required.");

            // the handle must be one of the plans GET /api/plans offers
            var plan = await FindPlan(planHandle, t);

            var claimKey = $"subscribe:{shopper}";
            await Claim(claimKey);
            try
            {
                var customerId = await FindOrCreateCustomer(shopper, t);
                var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
                var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

                var existing = await ListCustomerSubs(customerId, t);
                if (existing.Any(s => IsLive(s.State) && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal)))
                    throw new BillingException(409, "You already have a live subscription to this plan.");
                var knownIds = existing.Select(s => s.Id).ToHashSet();
                var startedAt = DateTimeOffset.UtcNow.AddMinutes(-1);

                SubscriptionResponse created;
                try
                {
                    created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                            }
                        }
                    }, cancellationToken: t);
                }
                catch (SdkConnectionException)
                {
                    // the write may have landed: settle by listing the customer's subscriptions
                    var after = await ListCustomerSubs(customerId, t);
                    var found = after.FirstOrDefault(s => !knownIds.Contains(s.Id) && IsLive(s.State) &&
                        string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal) && (s.CreatedAt == null || s.CreatedAt >= startedAt));
                    if (found?.Id == null)
                        throw new BillingException(503, "The subscription request was sent but Maxio did not confirm it; check your subscriptions before retrying.");
                    created = new SubscriptionResponse { Subscription = found };
                }
                var sub = created.Subscription;
                if (sub?.Id == null)
                    throw new BillingException(502, "Maxio did not return the new subscription.");
                _log.LogInformation("Subscribe: shopper {Shopper} plan {Plan} subscription {Id}", shopper, plan.Handle, sub.Id);
                return await ReadDto(sub.Id.Value, t);
            }
            finally
            {
                await Release(claimKey);
            }
        }, ct);

    public Task<SubscriptionDto> GetSubscriptionAsync(string shopper, int id, CancellationToken ct) =>
        Run(async t =>
        {
            await EnsureOwned(shopper, id, t);
            return await ReadDto(id, t);
        }, ct);

    public Task<SubscriptionDto> PauseAsync(string shopper, int id, CancellationToken ct) =>
        Run(async t =>
        {
            await EnsureOwned(shopper, id, t);
            var cur = await ReadSub(id, t);
            if (cur.State == SubscriptionState.OnHold)
                throw new BillingException(409, "The subscription is already paused.");
            var sub = await Write(id, t, () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                s => s.State == SubscriptionState.OnHold);
            return ToDto(sub, false);
        }, ct);

    public Task<SubscriptionDto> ResumeAsync(string shopper, int id, CancellationToken ct) =>
        Run(async t =>
        {
            await EnsureOwned(shopper, id, t);
            var cur = await ReadSub(id, t);
            if (cur.State != SubscriptionState.OnHold)
                throw new BillingException(409, "Only a paused subscription can be resumed.");
            var sub = await Write(id, t, () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                s => s.State != SubscriptionState.OnHold);
            return ToDto(sub, false);
        }, ct);

    public Task<SubscriptionDto> CancelAsync(string shopper, int id, CancellationToken ct) =>
        Run(async t =>
        {
            await EnsureOwned(shopper, id, t);
            var cur = await ReadSub(id, t);
            if (cur.State == SubscriptionState.Canceled)
                throw new BillingException(409, "The subscription is already canceled.");
            // retries are off for this DELETE: a replay after an unseen success would answer "already canceled"
            var sub = await Write(id, t, () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id },
                    new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 }, t),
                s => s.State == SubscriptionState.Canceled);
            return ToDto(sub, false);
        }, ct);

    public Task<SubscriptionDto> RestartAsync(string shopper, int id, CancellationToken ct) =>
        Run(async t =>
        {
            await EnsureOwned(shopper, id, t);
            var cur = await ReadSub(id, t);
            if (cur.State != SubscriptionState.Canceled)
                throw new BillingException(409, "Only a canceled subscription can be restarted.");
            var sub = await Write(id, t, () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
                }, new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 }, t),
                s => s.State != SubscriptionState.Canceled);
            return ToDto(sub, false);
        }, ct);

    public Task<SubscriptionDto> SwitchAsync(string shopper, int id, string? planHandle, CancellationToken ct) =>
        Run(async t =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new BillingException(400, "planHandle is required.");
            await EnsureOwned(shopper, id, t);
            var plan = await FindPlan(planHandle, t);
            var cur = await ReadSub(id, t);
            if (string.Equals(cur.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                throw new BillingException(409, "The subscription is already on this plan.");

            bool OnNewPlan(Subscription s) => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal);
            Subscription result;
            if (cur.State == SubscriptionState.Active || cur.State == SubscriptionState.Trialing)
            {
                result = await Write(id, t, () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                    }
                }, cancellationToken: t), OnNewPlan);
            }
            else
            {
                // canceled and other non-migratable states: change the product on the subscription itself
                result = await Write(id, t, () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false }
                    }
                }, cancellationToken: t), OnNewPlan);
            }

            var verified = await ReadSub(id, t);
            if (!OnNewPlan(verified))
                throw new BillingException(409, "Maxio accepted the request but the subscription is not on the new plan.");
            return ToDto(verified, true);
        }, ct);

    public Task<UsageResponse> UsageAsync(string shopper, int id, string? dateText, CancellationToken ct) =>
        Run(async t =>
        {
            if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                throw new BillingException(400, "date is required and must be a valid calendar date in the form YYYY-MM-DD.");
            var day = parsed.Date;
            await EnsureOwned(shopper, id, t);
            var sub = await ReadSub(id, t);
            var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;

            var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
            var metered = comps.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent).ToList();

            var response = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            // the bounds are midnights; widen by a day each side and keep only the usage created on the chosen day
            var since = new DateTimeOffset(day.AddDays(-1), offset);
            var until = new DateTimeOffset(day.AddDays(2), offset);
            foreach (var comp in metered)
            {
                decimal total = 0;
                int records = 0;
                for (int page = 1; ; page++)
                {
                    if (page > MAX_USAGE_PAGES) { response.Truncated = true; break; }
                    var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = comp!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PAGE_SIZE,
                    }, cancellationToken: t);
                    foreach (var u in usages.Select(x => x.Usage))
                    {
                        if (u?.CreatedAt == null || u.CreatedAt.Value.Date != day) continue;
                        records++;
                        total += ReadQuantity(u);
                    }
                    if (usages.Count < PAGE_SIZE) break;
                }
                response.Components.Add(new UsageComponentDto
                {
                    ComponentId = comp!.ComponentId,
                    ComponentHandle = comp.ComponentHandle,
                    Name = comp.Name,
                    UnitName = comp.UnitName,
                    Quantity = total,
                    Records = records,
                });
            }
            return response;
        }, ct);

    private static decimal ReadQuantity(Usage u)
    {
        var q = u.Quantity;
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ staff

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, int? catalogBrandId, CancellationToken ct) =>
        Run(async t =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
            if (monthlyPrice == null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
                throw new BillingException(400, "monthlyPrice must be positive with at most two decimals.");
            if (string.IsNullOrWhiteSpace(brand) && catalogBrandId == null) throw new BillingException(400, "brand is required.");

            // the brand must be one of the shop's catalog brands
            var catalog = await _brands.ListAsync(t);
            var cb = catalogBrandId != null
                ? catalog.FirstOrDefault(b => b.Id == catalogBrandId)
                : catalog.FirstOrDefault(b => string.Equals(b.Brand, brand!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (cb == null) throw new BillingException(400, "brand is not one of the catalog brands.");

            var handle = Slug(name);
            if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

            var claimKey = $"plan:{handle}";
            await Claim(claimKey);
            try
            {
                var familyId = await FindOrCreateFamily(cb, t);
                var cents = (long)decimal.Round(monthlyPrice.Value * 100m, 0);
                var req = new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                            RequireCreditCard = false,
                        }
                    }
                };
                ProductResponse created;
                try
                {
                    created = await _client.Products.CreateProduct(req, cancellationToken: t);
                }
                catch (SdkConnectionException)
                {
                    created = await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t);
                }
                if (created.Product == null) throw new BillingException(502, "Maxio did not return the new plan.");
                var dto = ToPlanDto(created.Product);
                dto.Brand ??= cb.Brand;
                return dto;
            }
            finally
            {
                await Release(claimKey);
            }
        }, ct);

    public Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) =>
        Run(async t =>
        {
            if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3) throw new BillingException(400, "currency must be a 3-letter ISO code.");
            if (price == null || price <= 0) throw new BillingException(400, "price must be positive.");
            var code = currency.Trim().ToUpperInvariant();

            var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
            var nonPrimary = site?.NonPrimaryCurrencies ?? Array.Empty<string>();
            if (!nonPrimary.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
                throw new BillingException(400, $"{code} is not a non-primary currency configured at the Maxio site.");

            var product = (await Read(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t), "plan")).Product;
            if (product?.ArchivedAt != null) throw new BillingException(404, "plan not found.");
            if (product?.DefaultProductPricePointId == null) throw new BillingException(409, "The plan has no default price point.");
            var ppId = product.DefaultProductPricePointId.Value;

            var pp = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = ppId,
                CurrencyPrices = true,
            }, cancellationToken: t)).PricePoint;
            if (pp == null) throw new BillingException(502, "Maxio did not return the price point.");
            if ((pp.TrialPriceInCents ?? 0) > 0 || (pp.InitialChargeInCents ?? 0) > 0)
                throw new BillingException(409, "The plan's price point has a trial or setup fee; currency prices for it are not supported.");
            if (pp.UseSiteExchangeRate == true)
                throw new BillingException(409, "The plan's price point uses the site exchange rate; it has no fixed currency prices.");

            var claimKey = $"currency:{ppId}:{code}";
            await Claim(claimKey);
            try
            {
                var existing = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                CurrencyPrice? result;
                if (existing?.Id != null)
                {
                    var upd = await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price.Value }]
                        }
                    }, cancellationToken: t);
                    result = upd.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    IReadOnlyList<CurrencyPrice> list;
                    try
                    {
                        list = (await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = ppId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = ToWholeUnits(price.Value), Role = CurrencyPriceRole.Baseline }]
                            }
                        }, cancellationToken: t)).CurrencyPrices;
                    }
                    catch (SdkConnectionException)
                    {
                        var re = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                        { ProductId = planId, PricePointId = ppId, CurrencyPrices = true }, cancellationToken: t)).PricePoint;
                        list = re?.CurrencyPrices ?? new List<CurrencyPrice>();
                    }
                    result = list.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                }
                if (result == null) throw new BillingException(409, "Maxio did not record the currency price.");
                return new CurrencyPriceDto { PlanId = planId, Currency = code, Price = (decimal)(result.Price ?? 0), FormattedPrice = result.FormattedPrice };
            }
            finally
            {
                await Release(claimKey);
            }
        }, ct);

    private static int ToWholeUnits(decimal price)
    {
        if (decimal.Round(price, 0) != price)
            throw new BillingException(400, "price must be a whole number of currency units when a currency price is first created.");
        return (int)price;
    }

    public Task<NextBillingDateDto> SetNextBillingDateAsync(int id, string? dateText, CancellationToken ct) =>
        Run(async t =>
        {
            if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                throw new BillingException(400, "date is required and must be a valid calendar date in the form YYYY-MM-DD.");
            var day = parsed.Date;
            var sub = await ReadSub(id, t);
            if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
                throw new BillingException(409, "Only an active or trialing subscription is billed, so its next billing date cannot be set.");
            var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;
            var siteToday = DateTimeOffset.UtcNow.ToOffset(offset).Date;
            if (day <= siteToday)
                throw new BillingException(400, "date must be in the future.");

            var at = new DateTimeOffset(day.AddHours(12), offset);
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: t);

            var after = await ReadSub(id, t);
            var applied = after.CurrentPeriodEndsAt?.ToOffset(offset).Date;
            if (applied != day)
                throw new BillingException(409, "Maxio did not apply the requested next billing date.");
            return new NextBillingDateDto { SubscriptionId = id, NextBillingDate = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        }, ct);

    // ---------------------------------------------------------------- helpers

    private static bool IsLive(SubscriptionState? s) =>
        s != null && s != SubscriptionState.Canceled && s != SubscriptionState.Expired && s != SubscriptionState.FailedToCreate;

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim().ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' || c is >= '0' and <= '9') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    private static PlanDto ToPlanDto(Product p) => new()
    {
        Id = p.Id,
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        MonthlyPrice = p.PriceInCents == null ? null : p.PriceInCents / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.ToString(),
        Brand = p.ProductFamily?.Name,
    };

    private static SubscriptionDto ToDto(Subscription s, bool includePaid) => new()
    {
        Id = s.Id,
        State = s.State?.ToString(),
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        BalanceInCents = s.BalanceInCents,
        Paid = includePaid && s.BalanceInCents != null ? s.BalanceInCents <= 0 : null,
        NextBillingAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    private async Task<SubscriptionDto> ReadDto(int id, CancellationToken t)
    {
        var sub = await ReadSub(id, t);
        if (sub.BalanceInCents == null)
            throw new BillingException(409, "The balance of the subscription is not available, so it cannot be determined whether it is paid.");
        return ToDto(sub, true);
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken t)
    {
        var r = await Read(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), "subscription");
        return r.Subscription ?? throw new BillingException(502, "Maxio did not return the subscription.");
    }

    /// <summary>Runs a Maxio read where a 404 means the thing does not exist.</summary>
    private static async Task<T> Read<T>(Func<Task<T>> read, string what)
    {
        try { return await read(); }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, $"{what} not found.", ex);
        }
    }

    /// <summary>
    /// A status write. When the connection fails after the write may have landed, the subscription is re-read
    /// and the outcome settled before returning.
    /// </summary>
    private async Task<Subscription> Write(int id, CancellationToken t, Func<Task<SubscriptionResponse>> write, Func<Subscription, bool> landed)
    {
        try
        {
            var r = await write();
            return r.Subscription ?? await ReadSub(id, t);
        }
        catch (SdkConnectionException)
        {
            var now = await ReadSub(id, t);
            if (landed(now)) return now;
            throw new BillingException(503, "The request was sent but Maxio did not confirm it, and the subscription was not changed.");
        }
    }

    private async Task<(List<Product> Products, bool Truncated)> LoadPlans(CancellationToken t)
    {
        var all = new List<Product>();
        for (int page = 1; page <= MAX_PLAN_PAGES; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: t);
            all.AddRange(batch.Select(b => b.Product).Where(p => p != null && p.ArchivedAt == null)!);
            if (batch.Count < PAGE_SIZE) return (all, false);
        }
        return (all, true);
    }

    private async Task<Product> FindPlan(string handle, CancellationToken t)
    {
        var (plans, _) = await LoadPlans(t);
        return plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal))
            ?? throw new BillingException(404, "plan not found: it is not one of the plans on offer.");
    }

    private async Task<int> FindOrCreateFamily(CatalogBrand brand, CancellationToken t)
    {
        var handle = $"brand-{brand.Id}";
        var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
        var f = families.Select(x => x.ProductFamily).FirstOrDefault(x => x != null && string.Equals(x.Handle, handle, StringComparison.Ordinal));
        if (f?.Id != null) return f.Id.Value;
        try
        {
            var created = await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } }
            }, cancellationToken: t);
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio did not return the brand family.");
        }
        catch (SdkConnectionException)
        {
            var re = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
            var found = re.Select(x => x.ProductFamily).FirstOrDefault(x => x != null && x.Handle == handle);
            return found?.Id ?? throw new BillingException(503, "The brand family request was sent but Maxio did not confirm it; retry.");
        }
    }

    private async Task<int> FindOrCreateCustomer(string shopper, CancellationToken t)
    {
        try
        {
            var c = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: t);
            if (c.Customer?.Id != null) return c.Customer.Id.Value;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { }

        var user = await _users.FindByNameAsync(shopper);
        var email = user?.Email ?? (shopper.Contains('@') ? shopper : null);
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(400, "Your account has no email address, so a billing customer cannot be created.");
        var local = email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = shopper }
                }
            }, cancellationToken: t);
            return created.Customer?.Id ?? throw new BillingException(502, "Maxio did not return the customer.");
        }
        catch (SdkConnectionException)
        {
            var c = await Read(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: t), "customer");
            return c.Customer?.Id ?? throw new BillingException(503, "The customer request was sent but Maxio did not confirm it; retry.");
        }
    }

    private async Task<List<Subscription>> ListCustomerSubs(int customerId, CancellationToken t)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t);
        return list.Select(x => x.Subscription).Where(s => s != null).ToList()!;
    }

    /// <summary>The id must be one of the caller's subscriptions; anything else is a 404.</summary>
    private async Task EnsureOwned(string shopper, int id, CancellationToken t)
    {
        int customerId;
        try
        {
            var c = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: t);
            if (c.Customer?.Id == null) throw new BillingException(404, "subscription not found.");
            customerId = c.Customer.Id.Value;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, "subscription not found.", ex);
        }
        var subs = await ListCustomerSubs(customerId, t);
        if (!subs.Any(s => s.Id == id)) throw new BillingException(404, "subscription not found.");
    }

    // ----------------------------------------------------------------- claims

    private async Task Claim(string key)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                _db.BillingClaims.Add(new BillingClaim { Key = key, ClaimedAt = DateTimeOffset.UtcNow });
                await _db.SaveChangesAsync();
                return;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                _db.ChangeTracker.Clear();
                var existing = await _db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key);
                if (existing != null && attempt == 0 && DateTimeOffset.UtcNow - existing.ClaimedAt > _claimExpiry)
                {
                    await Release(key); // stale claim left by a crashed request
                    continue;
                }
                throw new BillingException(409, "The same request is already in progress.", ex);
            }
        }
        throw new BillingException(409, "The same request is already in progress.");
    }

    private async Task Release(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            _db.BillingClaims.Remove(new BillingClaim { Key = key });
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            _log.LogWarning(ex, "Could not release billing claim {Key}", key);
        }
    }

    // ------------------------------------------------- budget + error mapping

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> body, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(_budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(503, "Maxio did not answer within the time allowed.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    private BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> e: return FromApi(e.StatusCode, Raw(e.Error), e);
            case ApiException<CreateSubscriptionError> e: return FromApi(e.StatusCode, Typed(e.Error, l => l), e);
            case ApiException<CreateProductError> e: return FromApi(e.StatusCode, Typed(e.Error, l => l), e);
            case ApiException<CreateProductFamilyError> e: return FromApi(e.StatusCode, Typed(e.Error, l => l), e);
            case ApiException<PauseSubscriptionError> e: return FromApi(e.StatusCode, Typed(e.Error, l => l), e);
            case ApiException<ResumeSubscriptionError> e: return FromApi(e.StatusCode, Typed(e.Error, l => l), e);
            case ApiException<ReactivateSubscriptionError> e: return FromApi(e.StatusCode, Typed(e.Error, l => l), e);
            case ApiException<MigrateSubscriptionProductError> e: return FromApi(e.StatusCode, Typed(e.Error, l => l), e);
            case ApiException<UpdateSubscriptionError> e: return FromApi(e.StatusCode, Typed(e.Error, l => l), e);
            case ApiException<CancelSubscriptionError> e:
                return FromApi(e.StatusCode, e.Error.TryGetCancelSubscriptionErrorResponse(out var c)
                    ? c.Match(l => string.Join("; ", l.Errors), s => JsonSerializer.Serialize(s)) : RawOf(e.Error), e);
            case ApiException<CreateCustomerError> e:
                return FromApi(e.StatusCode, e.Error.TryGetCustomerErrorResponse1(out var ce) ? JsonSerializer.Serialize(ce.Errors) : RawOf(e.Error), e);
            case ApiException<CreateProductCurrencyPricesError> e:
                return FromApi(e.StatusCode, e.Error.TryGetErrorArrayMapResponse1(out var m) ? JsonSerializer.Serialize(m.Errors) : RawOf(e.Error), e);
            case ApiException<UpdateProductCurrencyPricesError> e:
                return FromApi(e.StatusCode, e.Error.TryGetErrorArrayMapResponse1(out var m2) ? JsonSerializer.Serialize(m2.Errors) : RawOf(e.Error), e);
            case ResponseDeserializationException e:
                _log.LogError(e, "Maxio returned a body that could not be read (status {Status})", (int)e.StatusCode);
                return (int)e.StatusCode >= 400 && (int)e.StatusCode < 500
                    ? FromApi(e.StatusCode, "Maxio rejected the request.", e)
                    : new BillingException(502, "Maxio returned a response that could not be processed.", e);
            case ApiException e: return FromApi(e.StatusCode, "Maxio rejected the request.", e);
            case SdkTimeoutException e:
                _log.LogError(e, "Maxio timed out");
                return new BillingException(503, "Maxio did not answer in time.", e);
            case SdkConnectionException e:
                _log.LogError(e, "Maxio unreachable");
                return new BillingException(503, "Maxio is unreachable.", e);
            case AuthSchemeException e:
                _log.LogError(e, "Maxio credentials missing or not applicable");
                return new BillingException(502, "Billing is not available.", e);
            default:
                _log.LogError(ex, "Unexpected billing failure");
                return new BillingException(500, "Unexpected billing failure.", ex);
        }
    }

    private static string Typed<TE>(TE error, Func<ErrorListResponse1, ErrorListResponse1> _) where TE : ApiError
    {
        // every operation passed here declares an ErrorListResponse1 body; read it through its own accessor
        dynamic d = error;
        ErrorListResponse1? list;
        if ((bool)d.TryGetErrorListResponse1(out list) && list != null)
            return string.Join("; ", list.Errors);
        return RawOf(error);
    }

    private static string RawOf(ApiError e) => e.TryGetRawError(out var raw) ? Raw(raw) : "Maxio rejected the request.";

    private static string Raw(RawError raw)
    {
        var text = raw.ReadAsString();
        return string.IsNullOrWhiteSpace(text) ? "Maxio rejected the request." : (text.Length > 300 ? text[..300] : text);
    }

    private BillingException FromApi(System.Net.HttpStatusCode status, string message, Exception inner)
    {
        var code = (int)status;
        _log.LogWarning("Maxio answered {Status}: {Message}", code, message);
        if (code == 401 || code == 403) return new BillingException(502, "Billing is not available.", inner); // our credentials, not the caller's
        if (code == 429) return new BillingException(503, "Billing is busy; try again shortly.", inner);
        if (code == 422) return new BillingException(409, message, inner);
        if (code >= 400 && code < 500) return new BillingException(code, message, inner);
        return new BillingException(502, "Billing provider error.", inner);
    }
}
