using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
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

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int? Id, string? Handle, string? Name, string? Description, decimal MonthlyPrice, int? Interval, string? IntervalUnit, int? BrandId, string? Brand);
public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, string? State, bool Paid, long BalanceInCents, string? Currency,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);
public record UsageEntryDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? CreatedAt);
public record ComponentUsageDto(int? ComponentId, string? Name, string? UnitName, decimal TotalQuantity, bool Truncated, IReadOnlyList<UsageEntryDto> Usages);
public record UsageResponse(string Date, IReadOnlyList<ComponentUsageDto> Components);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

/// <summary>
/// Subscription billing over Maxio. Maxio is the system of record: nothing about plans or subscriptions
/// is stored here apart from short-lived write claims.
/// </summary>
public class MaxioBillingService
{
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 20;
    private const string FAMILY_PREFIX = "brand-";
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromSeconds(90);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _brands = brands;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ shopper features

    public Task<PlansResponse> ListPlansAsync(CancellationToken ct) => Within(ct, async t =>
    {
        var (plans, truncated) = await ListOfferedPlans(t);
        return new PlansResponse(plans.Select(ToPlanDto).ToList(), truncated);
    });

    public Task<SubscriptionDto> SubscribeAsync(string callerName, string? planHandle, CancellationToken ct) => Within(ct, async t =>
    {
        var reference = CallerReference(callerName);
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var plan = await RequireOfferedPlan(planHandle.Trim(), t);

        await using var claim = await Claim($"sub:{reference}:{plan.Handle}");

        var customer = await NotFoundAsNull(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t));
        if (customer?.Customer.Id is int customerId)
        {
            var existing = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t);
            if (existing.Any(s => s.Subscription?.Product?.Handle == plan.Handle && !IsCanceled(s.Subscription)))
                throw new BillingException(409, $"You already have a subscription to plan '{plan.Handle}'.");
        }

        var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
        // No card details are collected, so payment is collected by invoice/remittance rather than by card.
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var subscriptionReference = Guid.NewGuid().ToString("N");
        var body = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscription
            {
                ProductHandle = plan.Handle,
                PaymentCollectionMethod = method,
                Reference = subscriptionReference,
                CustomerReference = customer != null ? reference : null,
                CustomerAttributes = customer != null ? null : await NewCustomerAttributes(callerName, reference),
            }
        };

        try
        {
            var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest { Body = body }, cancellationToken: t);
            _logger.LogInformation("Subscribed {Caller} to {Plan}: subscription {Id}", reference, plan.Handle, created.Subscription?.Id);
            return ToSubscriptionDto(created.Subscription);
        }
        catch (SdkConnectionException ex)
        {
            // The write may have landed: settle it by the reference we sent.
            claim.KeepUntilExpiry();
            var found = await SettleBy(async () =>
            {
                try { return (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = subscriptionReference }, cancellationToken: t)).Subscription; }
                catch (ApiException<FindSubscriptionError> e) when ((int)e.StatusCode == 404) { return null; }
            }, ex);
            return ToSubscriptionDto(found);
        }
    });

    public Task<SubscriptionDto> GetSubscriptionAsync(string callerName, int subscriptionId, CancellationToken ct) => Within(ct, async t =>
        ToSubscriptionDto(await OwnedSubscription(callerName, subscriptionId, t)));

    public Task<SubscriptionDto> PauseAsync(string callerName, int id, CancellationToken ct) => StateChange(callerName, id, ct, "pause",
        s => IsOneOf(s, SubscriptionState.OnHold),
        (sub, t) => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t));

    public Task<SubscriptionDto> ResumeAsync(string callerName, int id, CancellationToken ct) => StateChange(callerName, id, ct, "resume",
        s => !IsOneOf(s, SubscriptionState.OnHold),
        (sub, t) => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t));

    public Task<SubscriptionDto> CancelAsync(string callerName, int id, CancellationToken ct) => StateChange(callerName, id, ct, "cancel",
        s => IsOneOf(s, SubscriptionState.Canceled),
        (sub, t) => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
        {
            SubscriptionId = id,
            Body = new CancellationRequest { Subscription = new CancellationOptions() }
        }, cancellationToken: t));

    public Task<SubscriptionDto> RestartAsync(string callerName, int id, CancellationToken ct) => StateChange(callerName, id, ct, "restart",
        s => !IsOneOf(s, SubscriptionState.Canceled),
        (sub, t) => Reactivate(id, t));

    public Task<SubscriptionDto> SwitchAsync(string callerName, int id, string? planHandle, CancellationToken ct) => Within(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var current = await OwnedSubscription(callerName, id, t);
        var plan = await RequireOfferedPlan(planHandle.Trim(), t);
        if (current.Product?.Handle == plan.Handle && !IsCanceled(current))
            throw new BillingException(409, $"The subscription is already on plan '{plan.Handle}'.");

        await using var claim = await Claim($"switch:{id}");
        try
        {
            if (IsCanceled(current))
            {
                // Put the new plan on the subscription first so the old plan is never charged, then bring it back to life.
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false } }
                }, cancellationToken: t);
                await Reactivate(id, t);
            }
            else if (IsOneOf(current.State, SubscriptionState.Active, SubscriptionState.Trialing))
            {
                await Migrate(id, plan.Handle!, true, t);
            }
            else
            {
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false } }
                }, cancellationToken: t);
            }
        }
        catch (SdkConnectionException ex)
        {
            claim.KeepUntilExpiry();
            var found = await SettleBy(async () =>
            {
                var s = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
                return s?.Product?.Handle == plan.Handle ? s : null;
            }, ex);
            return ToSubscriptionDto(found);
        }
        var after = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
        _logger.LogInformation("Subscription {Id} switched to {Plan}", id, plan.Handle);
        return ToSubscriptionDto(after);
    });

    public Task<UsageResponse> UsageForDayAsync(string callerName, int id, string? date, CancellationToken ct) => Within(ct, async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a calendar date in the form YYYY-MM-DD.");
        var sub = await OwnedSubscription(callerName, id, t);
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var until = since.AddDays(1);

        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
        var result = new List<ComponentUsageDto>();
        foreach (var c in components.Select(x => x.Component).Where(c => c != null && c.ArchivedAt == null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null))
        {
            var usages = new List<UsageEntryDto>();
            decimal total = 0;
            var truncated = false;
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) { truncated = true; break; }
                var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PAGE_SIZE,
                }, cancellationToken: t);
                foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                {
                    // Post-filter so a boundary quirk can never leak another day's usage.
                    if (u!.CreatedAt is { } created && DateOnly.FromDateTime(created.ToOffset(offset).DateTime) != day) continue;
                    var qty = QuantityText(u.Quantity);
                    if (decimal.TryParse(qty, NumberStyles.Number, CultureInfo.InvariantCulture, out var n)) total += n;
                    usages.Add(new UsageEntryDto(u.Id, qty, u.Memo, u.CreatedAt));
                }
                if (batch.Count < PAGE_SIZE) break;
            }
            result.Add(new ComponentUsageDto(c!.ComponentId, c.Name, c.UnitName, total, truncated, usages));
        }
        return new UsageResponse(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    });

    // ------------------------------------------------------------------ staff features

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, int? brandId, string? brandName, CancellationToken ct) => Within(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null or <= 0 || monthlyPrice > 1_000_000) throw new BillingException(400, "monthlyPrice must be a positive amount.");
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        var brands = await _brands.ListAsync(t);
        var brand = brandId != null ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brandName?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null)
            throw new BillingException(400, "brand must be a brand in the catalog (brandId or brand name). Valid brands: " +
                string.Join(", ", brands.Select(b => $"{b.Id}={b.Brand}")));

        await using var claim = await Claim($"plan:{handle}");
        var familyHandle = FAMILY_PREFIX + brand.Id;
        await EnsureFamily(familyHandle, brand.Brand, t);

        var body = new CreateProductRequest
        {
            ProductFamilyId = "handle:" + familyHandle,
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name.Trim(),
                    Handle = handle,
                    Description = name.Trim(),
                    PriceInCents = (long)Math.Round(monthlyPrice.Value * 100m, MidpointRounding.AwayFromZero),
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                }
            }
        };
        try
        {
            var created = await _client.Products.CreateProduct(body, cancellationToken: t);
            _logger.LogInformation("Created plan {Handle} for brand {Brand}", handle, brand.Id);
            return ToPlanDto(created.Product);
        }
        catch (SdkConnectionException ex)
        {
            claim.KeepUntilExpiry();
            var found = await SettleBy(async () =>
            {
                try { return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t)).Product; }
                catch (ApiException<RawError> e) when ((int)e.StatusCode == 404) { return null; }
            }, ex);
            return ToPlanDto(found);
        }
    });

    public Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) => Within(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new BillingException(400, "currency must be a three-letter ISO 4217 code.");
        if (price is null or <= 0 || price > 1_000_000) throw new BillingException(400, "price must be a positive amount.");
        var code = currency.Trim().ToUpperInvariant();

        var product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product;
        var plans = await OfferedBrandHandles(t);
        if (product == null || product.ArchivedAt != null || product.ProductFamily?.Handle == null || !plans.Contains(product.ProductFamily.Handle))
            throw new BillingException(404, $"Plan {planId} does not exist.");
        if (product.DefaultProductPricePointId is not int pricePointId)
            throw new BillingException(409, "The plan has no price point to price in another currency.");

        await using var claim = await Claim($"ccy:{planId}:{code}");
        var cents = (int)Math.Round(price.Value * 100m, MidpointRounding.AwayFromZero);
        try
        {
            await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = cents, Role = CurrencyPriceRole.Baseline }]
                }
            }, cancellationToken: t);
        }
        catch (SdkConnectionException ex)
        {
            claim.KeepUntilExpiry();
            await SettleBy<object>(async () =>
            {
                var read = await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(planId), PricePointId = PricePointIdModel.Int(pricePointId), CurrencyPrices = true
                }, cancellationToken: t);
                return read.PricePoint.CurrencyPrices?.Any(p => p.Currency == code) == true ? new object() : null;
            }, ex);
        }
        _logger.LogInformation("Priced plan {Plan} in {Currency}", planId, code);
        return new CurrencyPriceDto(planId, code, price.Value);
    });

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) => Within(ct, async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a calendar date in the form YYYY-MM-DD.");
        var sub = await ReadSubscriptionOrNotFound(id, t);
        if (!IsOneOf(sub.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue))
            throw new BillingException(409, $"The subscription is {sub.State?.Value ?? "in an unknown state"}; it will not be billed, so a billing date cannot be set.");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (target <= DateTimeOffset.UtcNow)
            throw new BillingException(400, "date must be in the future.");

        try
        {
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
            }, cancellationToken: t);
        }
        catch (SdkConnectionException ex)
        {
            await SettleBy(async () =>
            {
                var s = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
                return s?.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.ToOffset(offset).DateTime) == day ? s : null;
            }, ex);
        }
        var after = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
        if (after?.CurrentPeriodEndsAt is not { } ends || DateOnly.FromDateTime(ends.ToOffset(offset).DateTime) != day)
            throw new BillingException(502, "Maxio accepted the change but the subscription's next billing date is not the requested date.");
        _logger.LogInformation("Next billing date of subscription {Id} set to {Date}", id, day);
        return ToSubscriptionDto(after);
    });

    // ------------------------------------------------------------------ helpers: Maxio reads

    private Task<SubscriptionDto> StateChange(string callerName, int id, CancellationToken ct, string verb,
        Func<SubscriptionState?, bool> alreadyDone, Func<Subscription, CancellationToken, Task<SubscriptionResponse>> write) => Within(ct, async t =>
    {
        var current = await OwnedSubscription(callerName, id, t);
        if (alreadyDone(current.State))
            throw new BillingException(409, $"The subscription is {current.State?.Value}; it cannot be asked to {verb}.");
        try
        {
            var response = await write(current, t);
            _logger.LogInformation("Subscription {Id}: {Verb} ok, state {State}", id, verb, response.Subscription?.State?.Value);
            return ToSubscriptionDto(response.Subscription);
        }
        catch (SdkConnectionException ex)
        {
            var found = await SettleBy(async () =>
            {
                var s = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
                return s?.State == current.State ? null : s; // the state moved: the write landed
            }, ex);
            return ToSubscriptionDto(found);
        }
    });

    private Task<SubscriptionResponse> Reactivate(int id, CancellationToken t) =>
        _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            // Keep what the shopper owes: cancelling and restarting must not clear a balance.
            Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = Resume.ResumeOptions(new ResumeOptions { RequireResume = false }) }
        }, cancellationToken: t);

    private async Task Migrate(int id, string handle, bool preservePeriod, CancellationToken t)
    {
        try
        {
            await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = preservePeriod } }
            }, cancellationToken: t);
        }
        catch (ApiException<MigrateSubscriptionProductError> ex) when (preservePeriod && (int)ex.StatusCode == 422)
        {
            // Not eligible for a period-preserving migration: retry once as a plain migration.
            await Migrate(id, handle, false, t);
        }
    }

    private async Task<Subscription> ReadSubscriptionOrNotFound(int id, CancellationToken t)
    {
        try
        {
            var s = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
            return s ?? throw new BillingException(404, $"Subscription {id} does not exist.");
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, $"Subscription {id} does not exist.");
        }
    }

    /// <summary>A shopper only ever reaches their own subscription; someone else's looks like a missing one.</summary>
    private async Task<Subscription> OwnedSubscription(string callerName, int id, CancellationToken t)
    {
        var reference = CallerReference(callerName);
        var sub = await ReadSubscriptionOrNotFound(id, t);
        if (!string.Equals(sub.Customer?.Reference, reference, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, $"Subscription {id} does not exist.");
        return sub;
    }

    private async Task<(List<Product> Plans, bool Truncated)> ListOfferedPlans(CancellationToken t)
    {
        var offered = await OfferedBrandHandles(t);
        var plans = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) return (plans, true);
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: t);
            plans.AddRange(batch.Select(b => b.Product).Where(p => p != null && p.ArchivedAt == null && p.ProductFamily?.Handle != null && offered.Contains(p.ProductFamily.Handle))!);
            if (batch.Count < PAGE_SIZE) return (plans, false);
        }
    }

    private async Task<Product> RequireOfferedPlan(string handle, CancellationToken t)
    {
        var (plans, truncated) = await ListOfferedPlans(t);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
        if (plan != null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalogue is too large to verify the plan right now.");
        throw new BillingException(404, $"'{handle}' is not a plan you can subscribe to.");
    }

    private async Task<HashSet<string>> OfferedBrandHandles(CancellationToken t) =>
        (await _brands.ListAsync(t)).Select(b => FAMILY_PREFIX + b.Id).ToHashSet();

    private async Task EnsureFamily(string handle, string name, CancellationToken t)
    {
        if ((await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t)).Any(f => f.ProductFamily?.Handle == handle))
            return;
        try
        {
            await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = name, Handle = handle } }
            }, cancellationToken: t);
        }
        catch (ApiException<CreateProductFamilyError> ex) when ((int)ex.StatusCode == 422)
        {
            // Created concurrently by someone else? Accept it if it exists now.
            if (!(await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t)).Any(f => f.ProductFamily?.Handle == handle))
                throw;
        }
    }

    private async Task<CustomerAttributes> NewCustomerAttributes(string callerName, string reference)
    {
        var user = await _users.FindByNameAsync(callerName);
        var email = user?.Email ?? (callerName.Contains('@') ? callerName : null);
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(400, "Your account has no email address, so a billing customer cannot be created.");
        var local = email.Split('@')[0];
        return new CustomerAttributes { Reference = reference, Email = email, FirstName = local.Length > 0 ? local : "Shopper", LastName = "Shopper" };
    }

    // ------------------------------------------------------------------ helpers: mapping

    private static string CallerReference(string? callerName) =>
        string.IsNullOrWhiteSpace(callerName) ? throw new BillingException(401, "The token carries no user name.") : callerName.Trim().ToLowerInvariant();

    private static bool IsCanceled(Subscription? s) => IsOneOf(s?.State, SubscriptionState.Canceled);

    private static bool IsOneOf(SubscriptionState? state, params SubscriptionState[] states) =>
        state != null && states.Any(x => x == state);

    private static string? QuantityText(Quantity1? q)
    {
        if (q == null) return null;
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    private static PlanDto ToPlanDto(Product? p)
    {
        if (p == null) throw new BillingException(502, "Maxio returned no plan.");
        int? brandId = null;
        var h = p.ProductFamily?.Handle;
        if (h != null && h.StartsWith(FAMILY_PREFIX, StringComparison.Ordinal) && int.TryParse(h[FAMILY_PREFIX.Length..], out var b)) brandId = b;
        return new PlanDto(p.Id, p.Handle, p.Name, p.Description, (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value, brandId, p.ProductFamily?.Name);
    }

    private static SubscriptionDto ToSubscriptionDto(Subscription? s)
    {
        if (s == null) throw new BillingException(502, "Maxio returned no subscription.");
        // An unknown balance is never reported as "paid".
        if (s.BalanceInCents is not { } balance) throw new BillingException(502, "Maxio did not report the subscription's balance.");
        return new SubscriptionDto(s.Id, s.Product?.Handle, s.Product?.Name, s.State?.Value, balance <= 0, balance, s.Currency, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim().ToLowerInvariant())
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        return sb.ToString().Trim('-');
    }

    // ------------------------------------------------------------------ helpers: claims

    private sealed class ClaimScope : IAsyncDisposable
    {
        private readonly MaxioBillingService _owner;
        private readonly string _key;
        private bool _keep;
        public ClaimScope(MaxioBillingService owner, string key) { _owner = owner; _key = key; }
        public void KeepUntilExpiry() => _keep = true;
        public async ValueTask DisposeAsync()
        {
            if (!_keep) await _owner.Release(_key);
        }
    }

    /// <summary>Claim → Maxio call → release. The store refuses a second claim on the same key.</summary>
    private async Task<ClaimScope> Claim(string key)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                _db.MaxioWriteClaims.Add(new MaxioWriteClaim { Key = key, CreatedUtc = DateTime.UtcNow });
                await _db.SaveChangesAsync();
                return new ClaimScope(this, key);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                foreach (var e in _db.ChangeTracker.Entries<MaxioWriteClaim>().ToList()) e.State = EntityState.Detached;
                var existing = await _db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key);
                if (existing != null && DateTime.UtcNow - existing.CreatedUtc > ClaimLifetime)
                {
                    await Release(key); // stale: a request that never finished
                    continue;
                }
                throw new BillingException(409, "The same request is already being processed. Try again shortly.", ex);
            }
        }
        throw new BillingException(409, "The same request is already being processed. Try again shortly.");
    }

    private async Task Release(string key)
    {
        try
        {
            var claim = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key);
            if (claim != null)
            {
                _db.MaxioWriteClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release claim {Key}; it expires on its own", key);
        }
    }

    // ------------------------------------------------------------------ helpers: errors and budget

    /// <summary>Runs one request's Maxio calls inside a single time budget and turns every failure into a <see cref="BillingException"/>.</summary>
    private async Task<T> Within<T>(CancellationToken outer, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        cts.CancelAfter(CallBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (ApiException<RawError> ex) { throw Translate(ex.StatusCode, RawText(ex.Error), ex); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Translate(ex.StatusCode, ListText(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error), ex); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Translate(ex.StatusCode, ListText(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error), ex); }
        catch (ApiException<PauseSubscriptionError> ex) { throw Translate(ex.StatusCode, ListText(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error), ex); }
        catch (ApiException<ResumeSubscriptionError> ex) { throw Translate(ex.StatusCode, ListText(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error), ex); }
        catch (ApiException<ReactivateSubscriptionError> ex) { throw Translate(ex.StatusCode, ListText(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error), ex); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Translate(ex.StatusCode, ListText(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error), ex); }
        catch (ApiException<CreateProductError> ex) { throw Translate(ex.StatusCode, ListText(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error), ex); }
        catch (ApiException<CreateProductFamilyError> ex) { throw Translate(ex.StatusCode, ListText(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error), ex); }
        catch (ApiException<CreateProductCurrencyPricesError> ex)
        {
            var text = ex.Error.TryGetErrorArrayMapResponse1(out var m) && m.Errors != null
                ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"))
                : RawText(ex.Error);
            throw Translate(ex.StatusCode, text, ex);
        }
        catch (ApiException<CancelSubscriptionError> ex) { throw Translate(ex.StatusCode, RawText(ex.Error), ex); }
        catch (ApiException<FindSubscriptionError> ex) { throw Translate(ex.StatusCode, RawText(ex.Error), ex); }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio answered {Status} with a body that could not be read", (int)ex.StatusCode);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were refused");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
        catch (OperationCanceledException ex) when (!outer.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
    }

    private static string RawText(ApiError error) => error.TryGetRawError(out var raw) ? SafeRead(raw) : string.Empty;

    private static string RawText(RawError raw) => SafeRead(raw);

    private static string SafeRead(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("errors", out var errs))
                return errs.ValueKind == JsonValueKind.Array ? string.Join("; ", errs.EnumerateArray().Select(e => e.ToString())) : errs.ToString();
            return text;
        }
        catch (Exception) { return string.Empty; }
    }

    private static string ListText(ErrorListResponse1? list, ApiError error) =>
        list is { Errors.Count: > 0 } ? string.Join("; ", list.Errors) : RawText(error);

    private BillingException Translate(HttpStatusCode status, string maxioMessage, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio answered {Status}: {Message}", code, maxioMessage);
        var detail = string.IsNullOrWhiteSpace(maxioMessage) ? "" : ": " + maxioMessage;
        return code switch
        {
            404 => new BillingException(404, "Maxio could not find what was asked for" + detail, inner),
            409 => new BillingException(409, "Maxio refused the request because of the current state" + detail, inner),
            400 or 422 => new BillingException(422, "Maxio refused the request" + detail, inner),
            401 or 403 => new BillingException(502, "The billing system is unavailable.", inner), // our credentials, not the caller's fault
            429 => new BillingException(503, "The billing system is busy. Try again shortly.", inner),
            >= 400 and < 500 => new BillingException(code, "Maxio refused the request" + detail, inner),
            _ => new BillingException(502, "The billing system failed to process the request.", inner),
        };
    }

    private static async Task<T?> NotFoundAsNull<T>(Func<Task<T>> call) where T : class
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
    }

    /// <summary>
    /// After a connection failure on a write: re-read Maxio. Found → the write landed, carry on with it.
    /// Not found → it did not land. Re-read failed too → outcome unknown, never reported as a plain failure.
    /// </summary>
    private async Task<T> SettleBy<T>(Func<Task<T?>> reread, Exception original) where T : class
    {
        T? found;
        try { found = await reread(); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not settle a write whose outcome is unknown");
            throw new BillingException(502, "The billing system did not confirm the change and its outcome is unknown. Check before retrying.", original);
        }
        if (found != null) return found;
        throw new BillingException(502, "The billing system did not answer and the change was not applied. It is safe to retry.", original);
    }
}
