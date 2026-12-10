using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio. Maxio is the system of record: every answer is read from it.
/// </summary>
public class BillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, ClaimStore claims,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListResult> ListPlansAsync(CancellationToken ct) =>
        Run(c => ReadPlansAsync(c), ct);

    private async Task<PlanListResult> ReadPlansAsync(CancellationToken ct)
    {
        var result = new PlanListResult();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            foreach (var item in items)
            {
                var p = item.Product;
                if (p is null || p.ArchivedAt is not null) continue;
                result.Plans.Add(ToPlan(p));
            }
            if (items.Count < PageSize) return result;
        }
        result.Truncated = true;
        return result;
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval ?? 0,
        IntervalUnit = p.IntervalUnit?.Value ?? string.Empty,
        Brand = p.ProductFamily?.Name,
        DefaultPricePointId = p.DefaultProductPricePointId,
    };

    private async Task<PlanDto> FindPlanByHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw BillingException.BadRequest("A plan handle is required.");
        var plans = await ReadPlansAsync(ct);
        var found = plans.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (found is not null) return found;
        if (plans.Truncated) throw new BillingException(502, "The plan catalog is too large to search completely.");
        throw BillingException.NotFound($"There is no plan with handle '{handle.Trim()}'.");
    }

    private async Task<PlanDto> FindPlanById(int planId, CancellationToken ct)
    {
        var plans = await ReadPlansAsync(ct);
        var found = plans.Plans.FirstOrDefault(p => p.Id == planId);
        if (found is not null) return found;
        if (plans.Truncated) throw new BillingException(502, "The plan catalog is too large to search completely.");
        throw BillingException.NotFound($"There is no plan with id {planId}.");
    }

    // ------------------------------------------------------------ subscribe

    public Task<SubscriptionDto> SubscribeAsync(string caller, string? planHandle, CancellationToken ct) =>
        Run(async c =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw BillingException.BadRequest("A plan handle is required.");
            await using var claim = await _claims.ClaimAsync($"subscribe:{caller}:{planHandle.Trim().ToLowerInvariant()}", c);

            var plan = await FindPlanByHandle(planHandle, c);

            // No card details: the subscription is billed by invoice / remittance, never automatic.
            var site = await _client.Sites.ReadSite(cancellationToken: c);
            var ri = site.Site?.RelationshipInvoicingEnabled == true;
            var method = ri ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            int? customerId = null;
            try
            {
                var existing = await _client.Customers.ReadCustomerByReference(
                    new Req.Customers.ReadCustomerByReferenceRequest { Reference = caller }, cancellationToken: c);
                customerId = existing.Customer?.Id;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                customerId = null;
            }

            var reference = Guid.NewGuid().ToString("N");
            var sub = new CreateSubscription
            {
                ProductHandle = plan.Handle,
                PaymentCollectionMethod = method,
                Reference = reference,
            };
            if (customerId is not null)
            {
                sub = sub with { CustomerId = customerId };
            }
            else
            {
                var local = caller.Contains('@') ? caller[..caller.IndexOf('@')] : caller;
                sub = sub with
                {
                    CustomerAttributes = new CustomerAttributes
                    {
                        Reference = caller,
                        Email = caller.Contains('@') ? caller : $"{caller}@shoppers.invalid",
                        FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                        LastName = "Shopper",
                    },
                };
            }

            var created = await Write(
                cc => _client.Subscriptions.CreateSubscription(
                    new Req.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest { Subscription = sub },
                    }, cancellationToken: cc),
                async cc =>
                {
                    try
                    {
                        return await _client.Subscriptions.FindSubscription(
                            new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: cc);
                    }
                    catch (ApiException<FindSubscriptionError>)
                    {
                        return null;
                    }
                }, c);

            var created1 = created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
            // Re-read so the balance reflects the invoice the signup produced.
            var fresh = await ReadSub(created1.Id ?? 0, c);
            return ToSubscription(fresh, requireBalance: false);
        }, ct);

    // ----------------------------------------------------------------- read

    public Task<SubscriptionDto> GetSubscriptionAsync(string caller, int id, CancellationToken ct) =>
        Run(async c => ToSubscription(await ReadOwned(caller, id, c), requireBalance: true), ct);

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw BillingException.NotFound($"There is no subscription {id}.");
        }
    }

    /// <summary>Reads a subscription and checks that it belongs to the caller (not-owned = not found).</summary>
    private async Task<Subscription> ReadOwned(string caller, int id, CancellationToken ct)
    {
        var s = await ReadSub(id, ct);
        if (!string.Equals(s.Customer?.Reference, caller, StringComparison.Ordinal))
            throw BillingException.NotFound($"There is no subscription {id}.");
        return s;
    }

    private static SubscriptionDto ToSubscription(Subscription s, bool requireBalance)
    {
        if (s.BalanceInCents is null && requireBalance)
            throw new BillingException(502, "The balance of this subscription is unavailable right now.");
        var balance = s.BalanceInCents ?? 0;
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.Value ?? string.Empty,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            BalanceInCents = balance,
            Paid = balance <= 0,
            NextBillingDate = s.CurrentPeriodEndsAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
    }

    // ------------------------------------------------------- state changes

    public Task<SubscriptionDto> PauseAsync(string caller, int id, CancellationToken ct) =>
        Mutate(caller, id, "pause", async (s, c) =>
        {
            if (s.State == SubscriptionState.OnHold) throw BillingException.Conflict("The subscription is already paused.");
            if (s.State == SubscriptionState.Canceled) throw BillingException.Conflict("A canceled subscription cannot be paused.");
            return await Write(
                cc => _client.SubscriptionStatus.PauseSubscription(
                    new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: cc),
                cc => SettleState(id, x => x.State == SubscriptionState.OnHold, cc), c);
        }, ct);

    public Task<SubscriptionDto> ResumeAsync(string caller, int id, CancellationToken ct) =>
        Mutate(caller, id, "resume", async (s, c) =>
        {
            if (s.State != SubscriptionState.OnHold) throw BillingException.Conflict($"Only a paused subscription can be resumed; this one is {s.State?.Value}.");
            return await Write(
                cc => _client.SubscriptionStatus.ResumeSubscription(
                    new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: cc),
                cc => SettleState(id, x => x.State != SubscriptionState.OnHold, cc), c);
        }, ct);

    public Task<SubscriptionDto> CancelAsync(string caller, int id, CancellationToken ct) =>
        Mutate(caller, id, "cancel", async (s, c) =>
        {
            if (s.State == SubscriptionState.Canceled) throw BillingException.Conflict("The subscription is already canceled.");
            return await Write(
                cc => _client.SubscriptionStatus.CancelSubscription(
                    new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: cc),
                cc => SettleState(id, x => x.State == SubscriptionState.Canceled, cc), c);
        }, ct);

    public Task<SubscriptionDto> RestartAsync(string caller, int id, CancellationToken ct) =>
        Mutate(caller, id, "restart", async (s, c) =>
        {
            if (s.State != SubscriptionState.Canceled) throw BillingException.Conflict($"Only a canceled subscription can be restarted; this one is {s.State?.Value}.");
            return await Write(
                cc => _client.SubscriptionStatus.ReactivateSubscription(
                    new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        // keep what the shopper owes, so `paid` stays honest
                        Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
                    }, new RequestOptions { MaxRetries = 0 }, cc),
                cc => SettleState(id, x => x.State != SubscriptionState.Canceled, cc), c);
        }, ct);

    public Task<SubscriptionDto> SwitchAsync(string caller, int id, string? planHandle, CancellationToken ct) =>
        Mutate(caller, id, "switch", async (s, c) =>
        {
            var plan = await FindPlanByHandle(planHandle, c);
            if (string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                throw BillingException.Conflict("The subscription is already on that plan.");
            var noRetry = new RequestOptions { MaxRetries = 0 };
            var onTarget = (Subscription x) => string.Equals(x.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);
            if (s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing)
            {
                return await Write(
                    cc => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                            },
                        }, noRetry, cc),
                    cc => SettleState(id, onTarget, cc), c);
            }
            return await Write(
                cc => _client.Subscriptions.UpdateSubscription(
                    new Req.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle },
                        },
                    }, noRetry, cc),
                cc => SettleState(id, onTarget, cc), c);
        }, ct, expectedHandle: planHandle);

    /// <summary>One mutation per subscription at a time: claim, check ownership, act, then re-read the truth.</summary>
    private Task<SubscriptionDto> Mutate(string caller, int id, string action,
        Func<Subscription, CancellationToken, Task<SubscriptionResponse>> act, CancellationToken ct,
        string? expectedHandle = null) =>
        Run(async c =>
        {
            var current = await ReadOwned(caller, id, c);
            await using var claim = await _claims.ClaimAsync($"sub:{id}", c);
            // re-read under the claim so the state check is not stale
            current = await ReadOwned(caller, id, c);
            await act(current, c);
            var after = await ReadSub(id, c);
            if (expectedHandle is not null
                && !string.Equals(after.Product?.Handle, expectedHandle.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new BillingException(502, "Maxio did not put the subscription on the requested plan.");
            _logger.LogInformation("Subscription {Id} {Action}: now {State}", id, action, after.State?.Value);
            return ToSubscription(after, requireBalance: false);
        }, ct);

    private async Task<SubscriptionResponse?> SettleState(int id, Func<Subscription, bool> reached, CancellationToken ct)
    {
        var s = await ReadSub(id, ct);
        return reached(s) ? new SubscriptionResponse { Subscription = s } : null;
    }

    // ---------------------------------------------------------------- usage

    public Task<UsageDayDto> UsageAsync(string caller, int id, string? date, CancellationToken ct) =>
        Run(async c =>
        {
            var day = ParseDate(date, "date");
            var sub = await ReadOwned(caller, id, c);
            var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c);
            var result = new UsageDayDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = since.AddDays(1);
            foreach (var item in comps)
            {
                var comp = item.Component;
                if (comp?.ComponentId is null || comp.Kind != ComponentKind.MeteredComponent) continue;
                var dto = new ComponentUsageDto { ComponentId = comp.ComponentId.Value, ComponentName = comp.Name, UnitName = comp.UnitName };
                var complete = false;
                for (var page = 1; page <= MaxPages && !complete; page++)
                {
                    var usages = await _client.SubscriptionComponents.ListUsages(
                        new Req.SubscriptionComponents.ListUsagesRequest
                        {
                            SubscriptionIdOrReference = id,
                            ComponentId = comp.ComponentId.Value,
                            SinceDate = since,
                            UntilDate = until,
                            Page = page,
                            PerPage = PageSize,
                        }, cancellationToken: c);
                    foreach (var u in usages)
                    {
                        var usage = u.Usage;
                        if (usage?.CreatedAt is null) continue;
                        if (DateOnly.FromDateTime(usage.CreatedAt.Value.DateTime) != day) continue; // the site's own calendar day
                        var q = ReadQuantity(usage.Quantity);
                        dto.Usages.Add(new UsageEntryDto
                        {
                            Id = usage.Id,
                            Quantity = q,
                            Memo = usage.Memo,
                            CreatedAt = usage.CreatedAt.Value.ToString("o", CultureInfo.InvariantCulture),
                        });
                        dto.TotalQuantity += q;
                    }
                    if (usages.Count < PageSize) complete = true;
                }
                if (!complete) dto.Truncated = true;
                result.Components.Add(dto);
            }
            return result;
        }, ct);

    private static decimal ReadQuantity(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    private static readonly Regex DateShape = new(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.Compiled);

    private static DateOnly ParseDate(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text) || !DateShape.IsMatch(text.Trim())
            || !DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw BillingException.BadRequest($"'{name}' must be a real calendar date formatted YYYY-MM-DD.");
        return d;
    }

    // ------------------------------------------------------------ admin: plans

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct) =>
        Run(async c =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw BillingException.BadRequest("A plan name is required.");
            if (monthlyPrice is null || monthlyPrice < 0) throw BillingException.BadRequest("A monthly price of 0 or more is required.");
            if (decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value)
                throw BillingException.BadRequest("The monthly price may have at most 2 decimals.");
            if (string.IsNullOrWhiteSpace(brand)) throw BillingException.BadRequest("A brand is required.");

            var catalogBrands = await _brands.ListAsync(c);
            var match = catalogBrands.FirstOrDefault(b => string.Equals(b.Brand.Trim(), brand.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is null)
                throw BillingException.Unprocessable(
                    $"'{brand.Trim()}' is not a brand of the catalog. Brands: {string.Join(", ", catalogBrands.Select(b => b.Brand))}.");

            await using var claim = await _claims.ClaimAsync($"plan:{match.Brand.ToLowerInvariant()}:{name.Trim().ToLowerInvariant()}", c);

            var family = await FindOrCreateFamily(match.Brand.Trim(), c);
            var cents = (long)decimal.Round(monthlyPrice.Value * 100m, 0);
            var handle = $"{Slug(match.Brand)}-{Slug(name)}".Trim('-');
            if (Slug(name).Length == 0) throw BillingException.BadRequest("The plan name needs letters or digits.");
            var familyId = family.Id ?? throw new BillingException(502, "Maxio returned a product family without an id.");

            var created = await Write(
                cc => _client.Products.CreateProduct(
                    new Req.Products.CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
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
                    }, new RequestOptions { MaxRetries = 0 }, cc),
                async cc =>
                {
                    var plans = await ReadPlansAsync(cc);
                    var p = plans.Plans.FirstOrDefault(x => x.Name == name.Trim() && string.Equals(x.Brand, family.Name, StringComparison.OrdinalIgnoreCase));
                    return p is null ? null : new ProductResponse { Product = new Product { Id = p.Id, Handle = p.Handle, Name = p.Name, PriceInCents = p.PriceInCents, Interval = p.Interval, IntervalUnit = IntervalUnit.Month, ProductFamily = family, DefaultProductPricePointId = p.DefaultPricePointId } };
                }, c);
            var product = created.Product ?? throw new BillingException(502, "Maxio returned no product.");
            return ToPlan(product);
        }, ct);

    private static string Slug(string s) => Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    /// <summary>The family a brand maps to is the one already carrying the brand's name (or its derived handle).</summary>
    private async Task<ProductFamily> FindOrCreateFamily(string brand, CancellationToken ct)
    {
        async Task<ProductFamily?> Find(CancellationToken cc)
        {
            var families = await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: cc);
            var live = families.Select(f => f.ProductFamily).Where(f => f is not null && f.ArchivedAt is null).ToList();
            return live.FirstOrDefault(f => string.Equals(f!.Name?.Trim(), brand, StringComparison.OrdinalIgnoreCase))
                   ?? live.FirstOrDefault(f => string.Equals(f!.Handle, Slug(brand), StringComparison.OrdinalIgnoreCase));
        }

        var existing = await Find(ct);
        if (existing is not null) return existing;
        var created = await Write(
            cc => _client.ProductFamilies.CreateProductFamily(
                new Req.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } },
                }, new RequestOptions { MaxRetries = 0 }, cc),
            async cc =>
            {
                var f = await Find(cc);
                return f is null ? null : new ProductFamilyResponse { ProductFamily = f };
            }, ct);
        return created.ProductFamily ?? throw new BillingException(502, "Maxio returned no product family.");
    }

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) =>
        Run(async c =>
        {
            if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
                throw BillingException.BadRequest("A 3-letter currency code is required.");
            if (price is null || price <= 0) throw BillingException.BadRequest("A price greater than 0 is required.");
            var code = currency.Trim().ToUpperInvariant();
            await using var claim = await _claims.ClaimAsync($"ccy:{planId}:{code}", c);

            var plan = await FindPlanById(planId, c);
            var pricePointId = plan.DefaultPricePointId ?? throw BillingException.Unprocessable("The plan has no default price point.");

            var site = await _client.Sites.ReadSite(cancellationToken: c);
            if (string.Equals(site.Site?.Currency, code, StringComparison.OrdinalIgnoreCase))
                throw BillingException.Unprocessable($"{code} is already the currency of the plan.");
            // Whether the site defines the currency is Maxio's call: its refusal comes back as a 422 with its reason.

            // The API's price is a whole number of the currency's major units.
            if (decimal.Round(price.Value, 0) != price.Value)
                throw BillingException.Unprocessable("The currency price must be a whole number of currency units.");
            var whole = (int)price.Value;

            var pp = (await _client.ProductPricePoints.ReadProductPricePoint(
                new Req.ProductPricePoints.ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: c)).PricePoint ?? throw new BillingException(502, "Maxio returned no price point.");
            if (pp.TrialPriceInCents is not null || pp.InitialChargeInCents is not null)
                throw BillingException.Unprocessable("The plan's price point has a trial or initial charge, which needs its own currency prices.");

            var existing = pp.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, code, StringComparison.OrdinalIgnoreCase));
            var noRetry = new RequestOptions { MaxRetries = 0 };
            Task<CurrencyPricesResponse?> Settle(CancellationToken cc) => SettleCurrency(planId, pricePointId, code, whole, cc);

            if (existing?.Id is int existingId)
            {
                await Write(cc => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                    new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = existingId, Price = whole } },
                        },
                    }, noRetry, cc), Settle, c);
            }
            else
            {
                await Write(cc => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<CreateProductCurrencyPrice>
                            {
                                new() { Currency = code, Price = whole, Role = CurrencyPriceRole.Baseline },
                            },
                        },
                    }, noRetry, cc), Settle, c);
            }

            var verified = await SettleCurrency(planId, pricePointId, code, whole, c);
            if (verified is null) throw new BillingException(502, "Maxio did not show the requested currency price after saving it.");
            return new CurrencyPriceDto { PlanId = planId, PricePointId = pricePointId, Currency = code, Price = whole };
        }, ct);

    private async Task<CurrencyPricesResponse?> SettleCurrency(int planId, int pricePointId, string code, int whole, CancellationToken ct)
    {
        var pp = (await _client.ProductPricePoints.ReadProductPricePoint(
            new Req.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: ct)).PricePoint;
        var cp = pp?.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, code, StringComparison.OrdinalIgnoreCase));
        if (cp?.Price is double p && Math.Abs(p - whole) < 0.0001)
            return new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice> { cp } };
        return null;
    }

    // ------------------------------------------------- admin: next billing date

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) =>
        Run(async c =>
        {
            var day = ParseDate(date, "date");
            var sub = await ReadSub(id, c);
            var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
            var siteToday = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (day <= siteToday) throw BillingException.BadRequest("The next billing date must be in the future.");
            if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing
                && sub.State != SubscriptionState.PastDue && sub.State != SubscriptionState.SoftFailure)
                throw BillingException.Conflict($"A subscription that is {sub.State?.Value} will not be billed, so it has no next billing date.");

            await using var claim = await _claims.ClaimAsync($"sub:{id}", c);
            var when = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
            Func<Subscription, bool> reached = x => x.CurrentPeriodEndsAt is { } e
                && DateOnly.FromDateTime(e.ToOffset(offset).DateTime) == day;
            await Write(
                cc => _client.Subscriptions.UpdateSubscription(
                    new Req.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { NextBillingAt = when },
                        },
                    }, cancellationToken: cc),
                cc => SettleState(id, reached, cc), c);
            var after = await ReadSub(id, c);
            if (!reached(after))
                throw new BillingException(502, "Maxio did not show the requested next billing date after saving it.");
            return ToSubscription(after, requireBalance: false);
        }, ct);

    // -------------------------------------------------------- plumbing

    /// <summary>Bounds the whole call and turns every SDK failure into a BillingException.</summary>
    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Maxio did not answer in time.");
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new BillingException(504, "Maxio did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "Maxio could not be reached.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials rejected");
            throw new BillingException(502, "The billing system is not available.");
        }
    }

    /// <summary>
    /// Sends a write. When the connection fails after Maxio may have acted, the outcome is settled by
    /// re-reading Maxio instead of reporting a failure.
    /// </summary>
    private async Task<T> Write<T>(Func<CancellationToken, Task<T>> send, Func<CancellationToken, Task<T?>> settle, CancellationToken ct)
        where T : class
    {
        try
        {
            return await send(ct);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Write outcome unknown; re-reading Maxio");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            T? found = null;
            try { found = await settle(cts.Token); }
            catch (Exception inner) when (inner is SdkException or BillingException or OperationCanceledException)
            {
                _logger.LogWarning(inner, "Re-read after unknown outcome failed");
            }
            if (found is not null) return found;
            throw new BillingException(502, "The outcome of the change is unknown; check the subscription before retrying.", ex);
        }
    }

    private BillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var detail = Describe(ex);
        _logger.LogWarning("Maxio answered {Status}: {Detail}", status, detail);
        if (ex is ResponseDeserializationException)
            return new BillingException(502, "Maxio returned a response that could not be processed.", ex);
        // Our credentials or quota are not the caller's problem.
        if (status is 401 or 403) return new BillingException(502, "The billing system is not available.", ex);
        if (status == 429) return new BillingException(503, "The billing system is busy; try again shortly.", ex);
        if (status is >= 400 and < 500)
            return new BillingException(status, string.IsNullOrWhiteSpace(detail) ? "Maxio refused the request." : detail, ex);
        return new BillingException(502, "The billing system failed to process the request.", ex);
    }

    private static string? Describe(ApiException ex)
    {
        static string? List(ErrorListResponse1? e) => e is null ? null : string.Join(" ", e.Errors);
        static string? Raw(RawError r)
        {
            try { return Trim(r.ReadAsString()); } catch { return null; }
        }
        static string? Trim(string? s) => s is { Length: > 300 } ? s[..300] : s;

        switch (ex)
        {
            case ApiException<RawError> r: return Raw(r.Error);
            case ApiException<CreateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var a) ? List(a) : Raw2(e.Error);
            case ApiException<UpdateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var b) ? List(b) : Raw2(e.Error);
            case ApiException<PauseSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var d) ? List(d) : Raw2(e.Error);
            case ApiException<ResumeSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var f) ? List(f) : Raw2(e.Error);
            case ApiException<ReactivateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var g) ? List(g) : Raw2(e.Error);
            case ApiException<MigrateSubscriptionProductError> e: return e.Error.TryGetErrorListResponse1(out var h) ? List(h) : Raw2(e.Error);
            case ApiException<CreateProductError> e: return e.Error.TryGetErrorListResponse1(out var i) ? List(i) : Raw2(e.Error);
            case ApiException<CreateProductFamilyError> e: return e.Error.TryGetErrorListResponse1(out var j) ? List(j) : Raw2(e.Error);
            case ApiException<CreateProductCurrencyPricesError> e:
                return e.Error.TryGetErrorArrayMapResponse1(out var k) ? Trim(MapErrors(k.Errors)) : Raw2(e.Error);
            case ApiException<UpdateProductCurrencyPricesError> e:
                return e.Error.TryGetErrorArrayMapResponse1(out var l) ? Trim(MapErrors(l.Errors)) : Raw2(e.Error);
            case ApiException<CancelSubscriptionError> e: return Raw2(e.Error);
            default: return null;
        }

        static string? MapErrors(IReadOnlyDictionary<string, System.Text.Json.JsonElement>? errors)
        {
            if (errors is null) return null;
            return string.Join(" ", errors.Select(x =>
            {
                var texts = x.Value.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? x.Value.EnumerateArray().Select(v => v.ToString()).Distinct()
                    : new[] { x.Value.ToString() };
                return $"{x.Key}: {string.Join("; ", texts)}";
            }));
        }

        static string? Raw2(ApiError e) => e.TryGetRawError(out var r) ? Raw(r) : null;
    }
}
