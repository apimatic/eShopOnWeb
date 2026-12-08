using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// All Maxio calls of the PublicApi. Maxio is the system of record; nothing is stored locally.
/// </summary>
public class BillingService
{
    private const string FAMILY_PREFIX = "eshop-brand-";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    // In-flight writes: two identical requests share one Maxio write and the same result.
    private static readonly ConcurrentDictionary<string, Task<object?>> Flights = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, ILogger<BillingService> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<ListPlansResponse> ListPlans(IReadOnlyList<CatalogBrand> brands, CancellationToken ct) =>
        Guard(ct, async tok =>
        {
            var (plans, truncated) = await LoadOffered(brands, tok);
            var site = (await _client.Sites.ReadSite(cancellationToken: tok)).Site;
            foreach (var p in plans) p.Currency = site?.Currency;
            return new ListPlansResponse { Plans = plans, Truncated = truncated };
        });

    private async Task<(List<PlanDto> Plans, bool Truncated)> LoadOffered(IReadOnlyList<CatalogBrand> brands, CancellationToken ct)
    {
        var byHandle = brands.ToDictionary(b => FAMILY_PREFIX + b.Id, b => b);
        var plans = new List<PlanDto>();
        const int maxPages = 50;
        var truncated = false;
        for (var page = 1; page <= maxPages; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = 200 }, cancellationToken: ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p?.Id == null || p.Handle == null || p.ArchivedAt != null) continue;
                var fam = p.ProductFamily;
                if (fam?.Handle == null || fam.ArchivedAt != null || !byHandle.TryGetValue(fam.Handle, out var brand)) continue;
                plans.Add(ToPlan(p, brand));
            }
            if (batch.Count < 200) break;
            if (page == maxPages) truncated = true;
        }
        return (plans, truncated);
    }

    private static PlanDto ToPlan(Product p, CatalogBrand brand) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? "",
        Name = p.Name ?? "",
        BrandId = brand.Id,
        BrandName = brand.Brand,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private async Task<PlanDto> RequireOffered(string? handle, IReadOnlyList<CatalogBrand> brands, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, _) = await LoadOffered(brands, ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan == null) throw new BillingException(404, $"Plan '{handle}' is not a plan you can subscribe to.");
        return plan;
    }

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> Subscribe(string me, string? planHandle, IReadOnlyList<CatalogBrand> brands, CancellationToken ct) =>
        Guard(ct, async tok =>
        {
            var plan = await RequireOffered(planHandle, brands, tok);
            return await Once($"subscribe|{me.ToLowerInvariant()}|{plan.Handle}", async () =>
            {
                var site = (await _client.Sites.ReadSite(cancellationToken: tok)).Site;
                // No card: remittance on Relationship Invoicing sites, invoice otherwise.
                var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

                Customer? customer = null;
                try
                {
                    customer = (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = me }, cancellationToken: tok)).Customer;
                }
                catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { }

                if (customer?.Id != null)
                {
                    var existing = await FindLiveSubscription(customer.Id.Value, plan.Handle, tok);
                    if (existing != null) throw new BillingException(409, $"You already have a live subscription to plan '{plan.Handle}' (subscription {existing.Id}).");
                }

                var body = new CreateSubscription { ProductHandle = plan.Handle, PaymentCollectionMethod = method };
                if (customer != null)
                {
                    body = body with { CustomerReference = me };
                }
                else
                {
                    if (!me.Contains('@'))
                        throw new BillingException(400, "Your username is not an email address, so a billing customer cannot be created.");
                    var local = me.Split('@')[0];
                    body = body with
                    {
                        CustomerAttributes = new CustomerAttributes { FirstName = local, LastName = local, Email = me, Reference = me },
                    };
                }

                try
                {
                    var created = await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = body } },
                        NoRetry, tok);
                    return await Describe(created.Subscription, tok);
                }
                catch (SdkConnectionException)
                {
                    // Unknown outcome: look for the subscription the failed write may have created.
                    var found = await SettleCreated(me, plan.Handle, tok);
                    if (found != null) return await Describe(found, tok);
                    throw;
                }
            });
        });

    private async Task<Subscription?> SettleCreated(string me, string handle, CancellationToken ct)
    {
        try
        {
            var customer = (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = me }, cancellationToken: ct)).Customer;
            if (customer?.Id == null) return null;
            return await FindLiveSubscription(customer.Id.Value, handle, ct);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindLiveSubscription(int customerId, string handle, CancellationToken ct)
    {
        var subs = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return subs.Select(s => s.Subscription).FirstOrDefault(s =>
            s?.Product?.Handle == handle && IsLive(s.State));
    }

    private static bool IsLive(SubscriptionState? state) =>
        state != null && state.Value is not ("canceled" or "expired" or "failed_to_create");

    // ---------------------------------------------------------------- read / transitions

    public Task<SubscriptionDto> GetSubscription(string me, int id, CancellationToken ct) =>
        Guard(ct, async tok => await Describe(await ReadOwned(me, id, tok), tok));

    private async Task<Subscription> ReadOwned(string me, int id, CancellationToken ct)
    {
        var sub = await ReadAny(id, ct);
        if (!string.Equals(sub.Customer?.Reference, me, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReadAny(int id, CancellationToken ct)
    {
        try
        {
            var sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
            return sub ?? throw new BillingException(404, "Subscription not found.");
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
    }

    public Task<SubscriptionDto> Pause(string me, int id, CancellationToken ct) =>
        Transition(me, id, "pause", s => s.State?.Value is "active" or "trialing",
            "Only an active or trialing subscription can be paused",
            tok => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, tok), ct);

    public Task<SubscriptionDto> Resume(string me, int id, CancellationToken ct) =>
        Transition(me, id, "resume", s => s.State?.Value == "on_hold",
            "Only a paused subscription can be resumed",
            tok => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, tok), ct);

    public Task<SubscriptionDto> Cancel(string me, int id, CancellationToken ct) =>
        Transition(me, id, "cancel", s => s.State?.Value is not ("canceled" or "expired" or "failed_to_create"),
            "This subscription cannot be cancelled",
            tok => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, tok), ct);

    public Task<SubscriptionDto> Restart(string me, int id, CancellationToken ct) =>
        Transition(me, id, "restart", s => s.State?.Value == "canceled",
            "Only a cancelled subscription can be restarted",
            tok => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true },
                }, NoRetry, tok), ct);

    private Task<SubscriptionDto> Transition(string me, int id, string op, Func<Subscription, bool> allowed, string refusal,
        Func<CancellationToken, Task<SubscriptionResponse>> call, CancellationToken ct) =>
        Guard(ct, async tok =>
        {
            var before = await ReadOwned(me, id, tok);
            if (!allowed(before))
                throw new BillingException(409, $"{refusal} (it is {before.State?.Value}).");
            var key = $"{op}|{id}|{before.State?.Value}|{before.CurrentPeriodEndsAt:O}";
            return await Once(key, async () =>
            {
                try
                {
                    return await Describe((await call(tok)).Subscription, tok);
                }
                catch (SdkConnectionException)
                {
                    // Unknown outcome: re-read and report success if the transition took place.
                    var after = await TryReadAny(id, tok);
                    if (after != null && after.State?.Value != before.State?.Value) return await Describe(after, tok);
                    throw;
                }
            });
        });

    private async Task<Subscription?> TryReadAny(int id, CancellationToken ct)
    {
        try { return await ReadAny(id, ct); }
        catch (Exception ex) when (ex is SdkException or BillingException) { return null; }
    }

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> Switch(string me, int id, string? planHandle, IReadOnlyList<CatalogBrand> brands, CancellationToken ct) =>
        Guard(ct, async tok =>
        {
            var plan = await RequireOffered(planHandle, brands, tok);
            var before = await ReadOwned(me, id, tok);
            if (before.Product?.Handle == plan.Handle)
                throw new BillingException(409, $"The subscription is already on plan '{plan.Handle}'.");
            return await Once($"switch|{id}|{plan.Handle}|{before.Product?.Handle}", async () =>
            {
                try
                {
                    if (before.State?.Value is "active" or "trialing")
                    {
                        await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = id,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = false },
                                },
                            }, NoRetry, tok);
                    }
                    else
                    {
                        if (before.State?.Value == "canceled")
                        {
                            // Switching puts the shopper on the new plan: bring the cancelled subscription back first.
                            await _client.SubscriptionStatus.ReactivateSubscription(
                                new ReactivateSubscriptionOperationRequest
                                {
                                    SubscriptionId = id,
                                    Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true },
                                }, NoRetry, tok);
                        }
                        var current = await ReadAny(id, tok);
                        if (current.State?.Value is "active" or "trialing")
                        {
                            await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                                new MigrateSubscriptionProductRequest
                                {
                                    SubscriptionId = id,
                                    Body = new SubscriptionProductMigrationRequest
                                    {
                                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = false },
                                    },
                                }, NoRetry, tok);
                        }
                        else
                        {
                            await _client.Subscriptions.UpdateSubscription(
                                new UpdateSubscriptionOperationRequest
                                {
                                    SubscriptionId = id,
                                    Body = new UpdateSubscriptionRequest
                                    {
                                        Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false },
                                    },
                                }, NoRetry, tok);
                        }
                    }
                }
                catch (SdkConnectionException)
                {
                    var after = await TryReadAny(id, tok);
                    if (after?.Product?.Handle != plan.Handle) throw;
                }
                var now = await ReadAny(id, tok);
                if (now.Product?.Handle != plan.Handle)
                    throw new BillingException(409, $"Maxio did not move the subscription to plan '{plan.Handle}'.");
                return await Describe(now, tok);
            });
        });

    // ---------------------------------------------------------------- usage

    public Task<UsageResponse> Usage(string me, int id, DateOnly day, CancellationToken ct) =>
        Guard(ct, async tok =>
        {
            await ReadOwned(me, id, tok);
            var result = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: tok);
            var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            foreach (var c in components.Select(x => x.Component).Where(c => c?.ComponentId != null && c.Kind?.Value == "metered_component"))
            {
                var dto = new UsageComponentDto { ComponentId = c!.ComponentId, Name = c.Name, UnitName = c.UnitName };
                const int maxPages = 50;
                for (var page = 1; page <= maxPages; page++)
                {
                    var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(c.ComponentId!.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = 200,
                    }, cancellationToken: tok);
                    foreach (var u in batch.Select(b => b.Usage))
                    {
                        if (u?.CreatedAt == null) continue;
                        if (DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                        var qty = ParseQuantity(u.Quantity);
                        dto.Usages.Add(new UsageRowDto { Id = u.Id, RecordedAt = u.CreatedAt, Quantity = qty, Memo = u.Memo });
                        dto.TotalQuantity += qty ?? 0;
                    }
                    if (batch.Count < 200) break;
                    if (page == maxPages) result.Truncated = true;
                }
                result.Components.Add(dto);
            }
            return result;
        });

    private static decimal? ParseQuantity(Quantity1? q)
    {
        if (q == null) return null;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    // ---------------------------------------------------------------- staff: plans

    public Task<PlanDto> CreatePlan(string? name, decimal monthlyPrice, int brandId, IReadOnlyList<CatalogBrand> brands, CancellationToken ct) =>
        Guard(ct, async tok =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
            if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
                throw new BillingException(400, "monthlyPrice must be greater than zero with at most two decimals.");
            var brand = brands.FirstOrDefault(b => b.Id == brandId)
                ?? throw new BillingException(404, $"Catalog brand {brandId} does not exist.");
            var handle = Slug(name);
            if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
            var cents = (long)(monthlyPrice * 100m);

            return await Once($"plan|{brandId}|{handle}", async () =>
            {
                var familyHandle = FAMILY_PREFIX + brand.Id;
                var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: tok);
                var family = families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle && f.ArchivedAt == null);
                if (family?.Id == null)
                {
                    try
                    {
                        family = (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest
                            {
                                ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle },
                            },
                        }, NoRetry, tok)).ProductFamily;
                    }
                    catch (Exception ex) when (ex is SdkConnectionException or ApiException<CreateProductFamilyError>)
                    {
                        var again = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: tok);
                        family = again.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle);
                        if (family?.Id == null) throw;
                    }
                }

                var existing = await TryReadProductByHandle(handle, tok);
                if (existing != null)
                    throw new BillingException(409, $"A plan with handle '{handle}' already exists.");

                Product? product;
                try
                {
                    product = (await _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = family!.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Description = name.Trim(),
                                Handle = handle,
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            },
                        },
                    }, NoRetry, tok)).Product;
                }
                catch (SdkConnectionException)
                {
                    product = await TryReadProductByHandle(handle, tok);
                    if (product == null) throw;
                }
                return ToPlan(product!, brand);
            });
        });

    private async Task<Product?> TryReadProductByHandle(string handle, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
    }

    private static string Slug(string name) =>
        Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public Task<CurrencyPriceResponse> SetCurrencyPrice(int planId, string? currency, decimal price, IReadOnlyList<CatalogBrand> brands, CancellationToken ct) =>
        Guard(ct, async tok =>
        {
            if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
            if (price <= 0) throw new BillingException(400, "price must be greater than zero.");
            var code = currency.Trim().ToUpperInvariant();

            Product? product;
            try
            {
                product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: tok)).Product;
            }
            catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
            {
                throw new BillingException(404, "Plan not found.");
            }
            var (plans, _) = await LoadOffered(brands, tok);
            if (product?.Id == null || plans.All(p => p.Id != product.Id))
                throw new BillingException(404, "Plan not found.");

            var site = (await _client.Sites.ReadSite(cancellationToken: tok)).Site;
            var enabled = site?.NonPrimaryCurrencies ?? new List<string>();
            if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(400, $"{code} is the shop's primary currency; the monthly price already is its price.");
            // An empty list may just mean the site does not report it; Maxio then decides on the write.
            if (enabled.Count > 0 && !enabled.Contains(code, StringComparer.OrdinalIgnoreCase))
                throw new BillingException(400, $"Currency {code} is not enabled on the billing site. Enabled: {string.Join(", ", enabled)}.");
            if (product.DefaultProductPricePointId == null)
                throw new BillingException(409, "The plan has no default price point.");
            var pricePointId = product.DefaultProductPricePointId.Value;

            return await Once($"currency|{planId}|{code}", async () =>
            {
                var pp = await ReadPricePoint(planId, pricePointId, tok);
                if ((pp.TrialPriceInCents ?? 0) > 0 || (pp.InitialChargeInCents ?? 0) > 0)
                    throw new BillingException(409, "The plan has a trial or setup fee; pricing those in another currency is not supported.");
                var current = pp.CurrencyPrices?.FirstOrDefault(c =>
                    string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Role?.Value == "baseline");

                try
                {
                    if (current?.Id == null)
                    {
                        var whole = (int)Math.Floor(price);
                        var created = await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = code, Price = whole, Role = CurrencyPriceRole.Baseline } },
                            },
                        }, NoRetry, tok);
                        var id = created.CurrencyPrices.FirstOrDefault()?.Id;
                        if (whole != price && id != null) await UpdatePrice(pricePointId, id.Value, price, tok);
                    }
                    else
                    {
                        await UpdatePrice(pricePointId, current.Id.Value, price, tok);
                    }
                }
                catch (SdkConnectionException) { /* settled by the read-back below */ }

                var after = await ReadPricePoint(planId, pricePointId, tok);
                var now = after.CurrencyPrices?.FirstOrDefault(c =>
                    string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Role?.Value == "baseline");
                if (now?.Price == null || Math.Abs((decimal)now.Price.Value - price) > 0.005m)
                    throw new BillingException(502, "Maxio did not store the requested currency price.");
                return new CurrencyPriceResponse { PlanId = planId, Currency = code, Price = (decimal)now.Price.Value };
            });
        });

    private async Task<ProductPricePoint> ReadPricePoint(int planId, int pricePointId, CancellationToken ct) =>
        (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId),
            PricePointId = PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true,
        }, cancellationToken: ct)).PricePoint ?? throw new BillingException(502, "Maxio returned no price point.");

    private Task UpdatePrice(int pricePointId, int currencyPriceId, decimal price, CancellationToken ct) =>
        _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
        {
            ProductPricePointId = pricePointId,
            Body = new UpdateCurrencyPricesRequest
            {
                CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price } },
            },
        }, NoRetry, ct);

    // ---------------------------------------------------------------- staff: next billing date

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct) =>
        Guard(ct, async tok =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date must be formatted yyyy-MM-dd.");
            if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
                throw new BillingException(400, "date must be in the future.");
            var before = await ReadAny(id, tok);
            if (before.State?.Value is "canceled" or "expired" or "failed_to_create")
                throw new BillingException(409, $"A {before.State?.Value} subscription is not billed again.");

            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            try
            {
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                }, NoRetry, tok);
            }
            catch (SdkConnectionException) { /* settled by the read-back below */ }

            var after = await ReadAny(id, tok);
            var applied = Matches(after.CurrentPeriodEndsAt, day) || Matches(after.NextAssessmentAt, day);
            if (!applied) throw new BillingException(502, "Maxio did not apply the next billing date.");
            var dto = await Describe(after, tok);
            if (after.State?.Value == "on_hold") dto.Notes = "The subscription is paused; it is not billed until it is resumed.";
            return dto;
        });

    private static bool Matches(DateTimeOffset? value, DateOnly day) =>
        value is { } v && (DateOnly.FromDateTime(v.DateTime) == day || DateOnly.FromDateTime(v.UtcDateTime) == day);

    // ---------------------------------------------------------------- helpers

    private async Task<SubscriptionDto> Describe(Subscription? sub, CancellationToken ct)
    {
        if (sub?.Id == null) throw new BillingException(502, "Maxio returned no subscription.");
        return new SubscriptionDto
        {
            Id = sub.Id.Value,
            State = sub.State?.Value,
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            Balance = (sub.BalanceInCents ?? 0) / 100m,
            Paid = await IsPaid(sub, ct),
            CurrentPeriodEndsAt = sub.CurrentPeriodEndsAt,
        };
    }

    /// <summary>paid = the shopper owes nothing: zero balance and no open invoice with an amount due.</summary>
    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents != 0) return false;
        try
        {
            foreach (var status in new[] { InvoiceStatus.Open, InvoiceStatus.Processing })
            {
                for (var page = 1; ; page++)
                {
                    if (page > 10) return false; // capped: cannot prove nothing is owed
                    var batch = (await _client.Invoices.ListInvoices(new ListInvoicesRequest
                    {
                        SubscriptionId = sub.Id,
                        Status = status,
                        Page = page,
                        PerPage = 200,
                    }, cancellationToken: ct)).Invoices;
                    foreach (var inv in batch)
                    {
                        if (decimal.TryParse(inv.DueAmount, NumberStyles.Float, CultureInfo.InvariantCulture, out var due) && due > 0)
                            return false;
                    }
                    if (batch.Count < 200) break;
                }
            }
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Invoice check failed ({Status}); paid is based on the balance only.", (int)ex.StatusCode);
        }
        return true;
    }

    private static async Task<T> Once<T>(string key, Func<Task<T>> work) where T : class
    {
        while (true)
        {
            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var current = Flights.GetOrAdd(key, tcs.Task);
            if (current == tcs.Task)
            {
                try
                {
                    var result = await work();
                    tcs.SetResult(result);
                    return result;
                }
                catch
                {
                    tcs.SetResult(null); // released: waiting callers try for themselves
                    throw;
                }
                finally
                {
                    Flights.TryRemove(key, out _);
                }
            }
            var shared = await current;
            if (shared is T done) return done;
        }
    }

    private async Task<T> Guard<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (ApiException<RawError> ex) { throw Reject(ex, ex.Error.ReadAsString()); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Reject(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Reject(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<PauseSubscriptionError> ex) { throw Reject(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<ResumeSubscriptionError> ex) { throw Reject(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<ReactivateSubscriptionError> ex) { throw Reject(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Reject(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<CreateProductError> ex) { throw Reject(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<CreateProductFamilyError> ex) { throw Reject(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            throw Reject(ex, ex.Error.TryGetRawError(out var raw) ? raw.ReadAsString() : null);
        }
        catch (ApiException<CreateProductCurrencyPricesError> ex)
        {
            throw Reject(ex, ex.Error.TryGetErrorArrayMapResponse1(out var e) ? e.Errors == null ? null : System.Text.Json.JsonSerializer.Serialize(e.Errors) : null);
        }
        catch (ApiException<UpdateProductCurrencyPricesError> ex)
        {
            throw Reject(ex, ex.Error.TryGetErrorArrayMapResponse1(out var e) ? e.Errors == null ? null : System.Text.Json.JsonSerializer.Serialize(e.Errors) : null);
        }
        catch (ApiException ex)
        {
            // includes ResponseDeserializationException
            throw Reject(ex, null);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(503, "The billing system is unreachable.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio call failed");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    private static string? Reason(ErrorListResponse1? e) => e == null ? null : string.Join("; ", e.Errors);

    private BillingException Reject(ApiException ex, string? reason)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Reason}", status, ex.Method, ex.RequestUri, Trim(reason));
        if (status is 401 or 403) return new BillingException(502, "The billing system is not available.", ex);
        if (status == 429) return new BillingException(503, "The billing system is busy; try again later.", ex);
        if (status is >= 400 and < 500)
            return new BillingException(status, string.IsNullOrWhiteSpace(reason) ? "The billing system refused the request." : $"The billing system refused the request: {Trim(reason)}", ex);
        return new BillingException(502, "The billing system failed to process the request.", ex);
    }

    private static string Trim(string? s) => s == null ? "" : s.Length <= 300 ? s : s[..300];
}
