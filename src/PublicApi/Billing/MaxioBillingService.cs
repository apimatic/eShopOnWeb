using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models.Enums;
using M = MaxioAdvancedBilling.Models;
using E = MaxioAdvancedBilling.Errors;
using RCust = MaxioAdvancedBilling.Requests.Customers;
using RInv = MaxioAdvancedBilling.Requests.Invoices;
using RPf = MaxioAdvancedBilling.Requests.ProductFamilies;
using RPp = MaxioAdvancedBilling.Requests.ProductPricePoints;
using RProd = MaxioAdvancedBilling.Requests.Products;
using RSub = MaxioAdvancedBilling.Requests.Subscriptions;
using RSubComp = MaxioAdvancedBilling.Requests.SubscriptionComponents;
using RSubProd = MaxioAdvancedBilling.Requests.SubscriptionProducts;
using RSubStatus = MaxioAdvancedBilling.Requests.SubscriptionStatus;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one class that fronts the Maxio SDK: ownership, plan validation, state checks,
/// the total time budget and the translation of every Maxio failure into a <see cref="BillingException"/>.
/// </summary>
public class MaxioBillingService
{
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 25;
    private const string BRAND_PREFIX = "brand-";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    // The SDK must not resend a write; the outcome of an unsure write is settled by re-reading Maxio.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListDto> ListPlansAsync(CancellationToken ct) => Guard(async t =>
    {
        var (products, truncated) = await ListSubscribableProductsAsync(t);
        var brands = await _brands.ListAsync(t);
        return new PlanListDto(products.Select(p => ToPlan(p, brands)).ToList(), truncated);
    }, ct);

    private async Task<(List<M.Product> Products, bool Truncated)> ListSubscribableProductsAsync(CancellationToken ct)
    {
        var result = new List<M.Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var items = await _client.Products.ListProducts(new RProd.ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct);
            result.AddRange(items.Select(i => i.Product).Where(p => p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle) && p.Id != null));
            if (items.Count < PAGE_SIZE) return (result, false);
        }
        return (result, true);
    }

    /// <summary>The handle must be one the plan listing returns; the listing is re-read on every write.</summary>
    private async Task<M.Product> ResolvePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (products, truncated) = await ListSubscribableProductsAsync(ct);
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan != null) return plan;
        if (truncated) throw new BillingException(503, "The plan listing is incomplete; try again later.");
        throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    private static PlanDto ToPlan(M.Product p, IReadOnlyList<CatalogBrand> brands, IReadOnlyList<CurrencyPriceDto>? currencies = null)
    {
        int? brandId = null;
        string? brandName = null;
        var familyHandle = p.ProductFamily?.Handle;
        if (familyHandle != null && familyHandle.StartsWith(BRAND_PREFIX, StringComparison.Ordinal)
            && int.TryParse(familyHandle.AsSpan(BRAND_PREFIX.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            var brand = brands.FirstOrDefault(b => b.Id == id);
            if (brand != null) { brandId = brand.Id; brandName = brand.Brand; }
        }
        return new PlanDto(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, p.Description, (p.PriceInCents ?? 0) / 100m, brandId, brandName, currencies);
    }

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct) => Guard(async t =>
    {
        var plan = await ResolvePlanAsync(planHandle, t);
        var customerId = await EnsureCustomerAsync(user, t);

        // Two identical requests are one intent: serialise per (user, plan); the second one finds the
        // first one's subscription at Maxio and returns the same result.
        var gate = Locks.GetOrAdd($"sub:{user}:{plan.Handle}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(t);
        try
        {
            var existing = await FindLiveSubscriptionAsync(customerId, plan.Handle!, t);
            if (existing != null) return await ToDtoAsync(existing, t);

            var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
            var collection = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var request = new RSub.CreateSubscriptionOperationRequest
            {
                Body = new M.CreateSubscriptionRequest
                {
                    Subscription = new M.CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = collection,
                    }
                }
            };
            var created = await Write(
                async () => (await _client.Subscriptions.CreateSubscription(request, NoRetry, t)).Subscription,
                () => FindLiveSubscriptionAsync(customerId, plan.Handle!, t));
            if (created?.Id == null) throw new BillingException(502, "Maxio did not return the new subscription.");
            return await ToDtoAsync(await ReadSubscriptionAsync(created.Id.Value, t), t);
        }
        finally
        {
            gate.Release();
        }
    }, ct);

    private async Task<M.Subscription?> FindLiveSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await _client.Customers.ListCustomerSubscriptions(new RCust.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return subs.Select(s => s.Subscription)
            .Where(s => s != null && s.Product?.Handle == planHandle
                        && s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired)
            .OrderByDescending(s => s!.Id)
            .FirstOrDefault();
    }

    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        async Task<int?> Lookup()
        {
            try
            {
                var c = await _client.Customers.ReadCustomerByReference(new RCust.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct);
                return c.Customer.Id;
            }
            catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
            {
                return null;
            }
        }

        var id = await Lookup();
        if (id != null) return id.Value;

        var account = await _users.FindByNameAsync(user);
        var email = account?.Email;
        if (string.IsNullOrWhiteSpace(email) && user.Contains('@')) email = user;
        if (string.IsNullOrWhiteSpace(email)) throw new BillingException(422, "The account has no email address, so it cannot be billed.");
        var local = email.Split('@')[0];

        try
        {
            var created = await Write(
                async () => (await _client.Customers.CreateCustomer(new RCust.CreateCustomerOperationRequest
                {
                    Body = new M.CreateCustomerRequest
                    {
                        Customer = new M.CreateCustomer { FirstName = local, LastName = local, Email = email, Reference = user }
                    }
                }, NoRetry, ct)).Customer,
                async () => (await Lookup()) is { } found ? new M.Customer { Id = found } : null);
            if (created?.Id != null) return created.Id.Value;
        }
        catch (BillingException)
        {
            // the customer may exist already (another request / instance): re-read by the reference we sent
            var again = await Lookup();
            if (again != null) return again.Value;
            throw;
        }
        return (await Lookup()) ?? throw new BillingException(502, "Maxio did not return the customer.");
    }

    // ---------------------------------------------------------------- read / ownership

    private async Task<M.Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(new RSub.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.", ex);
        }
    }

    /// <summary>A shopper only ever reaches their own subscriptions; anyone else's answers 404.</summary>
    private async Task<M.Subscription> LoadOwnedAsync(int id, string user, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    public Task<SubscriptionDto> GetSubscriptionAsync(string user, int id, CancellationToken ct) => Guard(async t =>
        await ToDtoAsync(await LoadOwnedAsync(id, user, t), t), ct);

    private async Task<SubscriptionDto> ToDtoAsync(M.Subscription s, CancellationToken ct, string? note = null)
    {
        var (paid, due) = await IsPaidAsync(s, ct);
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Handle ?? "", s.Product?.Name ?? "",
            paid, due, s.NextAssessmentAt, s.CurrentPeriodEndsAt, s.CanceledAt, note);
    }

    /// <summary>paid = the shopper owes nothing on the subscription.</summary>
    private async Task<(bool Paid, decimal Due)> IsPaidAsync(M.Subscription s, CancellationToken ct)
    {
        decimal due = (s.BalanceInCents ?? 0) / 100m;
        var owes = s.BalanceInCents is > 0;
        if (s.State == SubscriptionState.PastDue || s.State == SubscriptionState.Unpaid
            || s.State == SubscriptionState.SoftFailure || s.State == SubscriptionState.Suspended)
            owes = true;

        if (!owes && s.Id != null)
        {
            try
            {
                for (var page = 1; page <= 5 && !owes; page++)
                {
                    var r = await _client.Invoices.ListInvoices(new RInv.ListInvoicesRequest
                    {
                        SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = 100
                    }, cancellationToken: ct);
                    foreach (var inv in r.Invoices)
                    {
                        if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d > 0)
                        {
                            owes = true;
                            due += d;
                        }
                    }
                    if (r.Invoices.Count < 100) break;
                    if (page == 5) owes = true; // cannot prove nothing is owed
                }
            }
            catch (ApiException ex)
            {
                _logger.LogWarning("Maxio invoice lookup failed with HTTP {Status}; paid is derived from balance and state only.", (int)ex.StatusCode);
            }
        }
        return (!owes, due);
    }

    // ---------------------------------------------------------------- pause / resume / cancel / restart

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) => Guard(async t =>
    {
        var sub = await LoadOwnedAsync(id, user, t);
        var s = sub.State;
        if (s == SubscriptionState.OnHold || s == SubscriptionState.Paused) throw new BillingException(409, "The subscription is already paused.");
        if (s != SubscriptionState.Active && s != SubscriptionState.Trialing && s != SubscriptionState.PastDue && s != SubscriptionState.SoftFailure)
            throw new BillingException(409, $"A subscription that is {s?.Value} cannot be paused.");
        await Write(
            async () => (await _client.SubscriptionStatus.PauseSubscription(new RSubStatus.PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, t)).Subscription,
            () => SettleAsync(id, x => x.State == SubscriptionState.OnHold, t));
        return await ToDtoAsync(await ReadSubscriptionAsync(id, t), t);
    }, ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) => Guard(async t =>
    {
        var sub = await LoadOwnedAsync(id, user, t);
        if (sub.State != SubscriptionState.OnHold && sub.State != SubscriptionState.Paused)
            throw new BillingException(409, "Only a paused subscription can be resumed.");
        await Write(
            async () => (await _client.SubscriptionStatus.ResumeSubscription(new RSubStatus.ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t)).Subscription,
            () => SettleAsync(id, x => x.State != SubscriptionState.OnHold && x.State != SubscriptionState.Paused, t));
        return await ToDtoAsync(await ReadSubscriptionAsync(id, t), t);
    }, ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) => Guard(async t =>
    {
        var sub = await LoadOwnedAsync(id, user, t);
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
            throw new BillingException(409, "The subscription is already cancelled.");
        await Write(
            async () => (await _client.SubscriptionStatus.CancelSubscription(new RSubStatus.CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, t)).Subscription,
            () => SettleAsync(id, x => x.State == SubscriptionState.Canceled, t));
        return await ToDtoAsync(await ReadSubscriptionAsync(id, t), t);
    }, ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) => Guard(async t =>
    {
        var sub = await LoadOwnedAsync(id, user, t);
        if (!IsRestartable(sub.State)) throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        await ReactivateAsync(id, t);
        return await ToDtoAsync(await ReadSubscriptionAsync(id, t), t);
    }, ct);

    private static bool IsRestartable(SubscriptionState? s) =>
        s == SubscriptionState.Canceled || s == SubscriptionState.Unpaid || s == SubscriptionState.TrialEnded;

    private static bool IsLive(SubscriptionState? s) => s == SubscriptionState.Active || s == SubscriptionState.Trialing;

    private Task ReactivateAsync(int id, CancellationToken ct) => Write(
        async () => (await _client.SubscriptionStatus.ReactivateSubscription(new RSubStatus.ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new M.ReactivateSubscriptionRequest { PreserveBalance = true }
        }, NoRetry, ct)).Subscription,
        () => SettleAsync(id, x => !IsRestartable(x.State), ct));

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct) => Guard(async t =>
    {
        var sub = await LoadOwnedAsync(id, user, t);
        var plan = await ResolvePlanAsync(planHandle, t);

        if (IsLive(sub.State))
        {
            if (sub.Product?.Handle == plan.Handle) throw new BillingException(409, "The subscription is already on that plan.");
            await Write(
                async () => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new RSubProd.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new M.SubscriptionProductMigrationRequest
                    {
                        Migration = new M.SubscriptionProductMigration { ProductHandle = plan.Handle }
                    }
                }, NoRetry, t)).Subscription,
                () => SettleAsync(id, x => x.Product?.Handle == plan.Handle, t));
        }
        else if (IsRestartable(sub.State))
        {
            // A cancelled subscription: put it on the new plan, then bring it back to life on it.
            if (sub.Product?.Handle != plan.Handle)
            {
                await Write(
                    async () => (await _client.Subscriptions.UpdateSubscription(new RSub.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { ProductHandle = plan.Handle } }
                    }, null, t)).Subscription,
                    () => SettleAsync(id, x => x.Product?.Handle == plan.Handle, t));
            }
            await ReactivateAsync(id, t);
        }
        else
        {
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be switched to another plan.");
        }

        var after = await ReadSubscriptionAsync(id, t);
        if (after.Product?.Handle != plan.Handle || IsRestartable(after.State) || after.State == SubscriptionState.Canceled)
            throw new BillingException(502, $"The subscription is {after.State?.Value} on plan '{after.Product?.Handle}' after the switch; it did not end up active on '{plan.Handle}'.");
        return await ToDtoAsync(after, t);
    }, ct);

    // ---------------------------------------------------------------- usage

    public Task<UsageDayDto> GetUsageAsync(string user, int id, DateOnly day, CancellationToken ct) => Guard(async t =>
    {
        await LoadOwnedAsync(id, user, t);
        var components = new List<M.SubscriptionComponent>();
        var truncated = false;
        // The component list has no paging parameters: one response holds them all.
        var list = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new RSubComp.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
        components.AddRange(list.Select(c => c.Component).Where(c => c != null && c.ComponentId != null && c.Kind == ComponentKind.MeteredComponent)!);

        // Maxio reads since/until as dates at midnight; ask for [day, day+1] and keep only that calendar day,
        // judged in the offset Maxio returned (the site's time zone).
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<ComponentUsageDto>();
        foreach (var comp in components.DistinctBy(c => c.ComponentId))
        {
            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) { truncated = true; break; }
                var usages = await _client.SubscriptionComponents.ListUsages(new RSubComp.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PAGE_SIZE,
                }, cancellationToken: t);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, ParseQuantity(u.Quantity), u.Memo));
                }
                if (usages.Count < PAGE_SIZE) break;
            }
            result.Add(new ComponentUsageDto(comp.ComponentId!.Value, comp.Name, comp.UnitName, entries.Sum(e => e.Quantity), entries));
        }
        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "The day is the calendar day in the billing site's time zone.", truncated, result);
    }, ct);

    private static decimal ParseQuantity(M.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    public Task<(PlanDto Plan, bool Created)> CreatePlanAsync(string? name, decimal? monthlyPrice, int? brandId, CancellationToken ct) => Guard(async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null or <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value)
            throw new BillingException(400, "monthlyPrice must be greater than zero with at most 2 decimals.");
        if (brandId == null) throw new BillingException(400, "brandId is required.");
        var brands = await _brands.ListAsync(t);
        var brand = brands.FirstOrDefault(b => b.Id == brandId);
        if (brand == null) throw new BillingException(422, $"Brand {brandId} is not in the catalog.");

        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var cents = (long)decimal.Round(monthlyPrice.Value * 100m);

        var gate = Locks.GetOrAdd($"plan:{brand.Id}:{handle}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(t);
        try
        {
            var existing = await TryReadProductByHandle(handle, t);
            if (existing != null) return (ToExistingPlan(existing, brand, brands, cents), false);

            var familyId = await EnsureFamilyAsync(brand, t);
            var created = await Write(
                async () => (await _client.Products.CreateProduct(new RProd.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new M.CreateOrUpdateProductRequest
                    {
                        Product = new M.CreateOrUpdateProduct
                        {
                            Name = name.Trim(), Handle = handle, Description = name.Trim(), PriceInCents = cents,
                            Interval = 1, IntervalUnit = IntervalUnit.Month,
                        }
                    }
                }, NoRetry, t)).Product,
                () => TryReadProductByHandle(handle, t));
            if (created?.Id == null) throw new BillingException(502, "Maxio did not return the new plan.");
            return (ToPlan(created, brands), true);
        }
        finally
        {
            gate.Release();
        }
    }, ct);

    private static PlanDto ToExistingPlan(M.Product existing, CatalogBrand brand, IReadOnlyList<CatalogBrand> brands, long cents)
    {
        var plan = ToPlan(existing, brands);
        if (existing.ArchivedAt != null || plan.BrandId != brand.Id || existing.PriceInCents != cents)
            throw new BillingException(409, $"A different plan with handle '{existing.Handle}' already exists.");
        return plan;
    }

    private async Task<M.Product?> TryReadProductByHandle(string handle, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProductByHandle(new RProd.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = BRAND_PREFIX + brand.Id.ToString(CultureInfo.InvariantCulture);
        async Task<M.ProductFamily?> Find() =>
            (await _client.ProductFamilies.ListProductFamilies(new RPf.ListProductFamiliesRequest(), cancellationToken: ct))
            .Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.Handle == handle && f.ArchivedAt == null);

        var found = await Find();
        if (found?.Id != null) return found.Id.Value;
        try
        {
            var created = await Write(
                async () => (await _client.ProductFamilies.CreateProductFamily(new RPf.CreateProductFamilyOperationRequest
                {
                    Body = new M.CreateProductFamilyRequest { ProductFamily = new M.CreateProductFamily { Name = brand.Brand, Handle = handle } }
                }, NoRetry, ct)).ProductFamily,
                Find);
            if (created?.Id != null) return created.Id.Value;
        }
        catch (BillingException)
        {
            found = await Find(); // created by someone else in between
            if (found?.Id != null) return found.Id.Value;
            throw;
        }
        throw new BillingException(502, "Maxio did not return the product family.");
    }

    private static string Slug(string name) =>
        Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public Task<PlanDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) => Guard(async t =>
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency must be a 3-letter ISO code.");
        if (price is null or <= 0 || decimal.Round(price.Value, 2) != price.Value)
            throw new BillingException(400, "price must be greater than zero with at most 2 decimals.");
        var code = currency.Trim().ToUpperInvariant();

        M.Product product;
        try
        {
            product = (await _client.Products.ReadProduct(new RProd.ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, "Plan not found.", ex);
        }
        if (product.ArchivedAt != null) throw new BillingException(404, "Plan not found.");
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point.");

        var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
        if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the plan's primary currency.");

        async Task<IReadOnlyList<M.CurrencyPrice>> Current() =>
            (await _client.ProductPricePoints.ReadProductPricePoint(new RPp.ReadProductPricePointRequest
            {
                ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true
            }, cancellationToken: t)).PricePoint.CurrencyPrices ?? [];

        var existing = (await Current()).FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            if ((decimal?)existing.Price == price) return await PlanWithCurrenciesAsync(product, t, await Current());
            throw new BillingException(409, $"The plan is already priced in {code} at {existing.Price}.");
        }

        // Maxio itself refuses a currency that is not defined on the site (422 with its reason).
        var made = await Write<IReadOnlyList<M.CurrencyPrice>>(
            async () => (await _client.ProductPricePoints.CreateProductCurrencyPrices(new RPp.CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new M.CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new M.CreateProductCurrencyPrice { Currency = code, Price = CurrencyUnits(price.Value), Role = CurrencyPriceRole.Baseline }]
                }
            }, NoRetry, t)).CurrencyPrices,
            async () => (await Current()).Where(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } l ? l : null);

        // The create operation takes whole units only: set the exact price afterwards when it has cents.
        var row = made?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        if (row?.Id != null && (decimal?)row.Price != price)
        {
            await _client.ProductPricePoints.UpdateProductCurrencyPrices(new RPp.UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new M.UpdateCurrencyPricesRequest { CurrencyPrices = [new M.UpdateCurrencyPrice { Id = row.Id.Value, Price = (double)price.Value }] }
            }, null, t);
        }
        return await PlanWithCurrenciesAsync(product, t, await Current());
    }, ct);

    /// <summary>The create operation's price is an integer (whole units).</summary>
    private static int CurrencyUnits(decimal price) => (int)decimal.Round(price, MidpointRounding.AwayFromZero);

    private async Task<PlanDto> PlanWithCurrenciesAsync(M.Product product, CancellationToken ct, IReadOnlyList<M.CurrencyPrice> prices)
    {
        var brands = await _brands.ListAsync(ct);
        var dtos = prices.Select(c => new CurrencyPriceDto(c.Currency ?? "", (decimal)(c.Price ?? 0))).ToList();
        return ToPlan(product, brands, dtos);
    }

    // ---------------------------------------------------------------- staff: next billing date

    public Task<SubscriptionDto> SetNextBillingAsync(int id, string? nextBillingAt, CancellationToken ct) => Guard(async t =>
    {
        if (string.IsNullOrWhiteSpace(nextBillingAt)) throw new BillingException(400, "nextBillingAt is required.");
        var sub = await ReadSubscriptionAsync(id, t);

        var s = sub.State;
        if (!(IsLive(s) || s == SubscriptionState.PastDue || s == SubscriptionState.SoftFailure || s == SubscriptionState.Unpaid || s == SubscriptionState.Assessing))
            throw new BillingException(409, $"A subscription that is {s?.Value} is not billed again, so it has no next billing date.");
        if (sub.CancelAtEndOfPeriod == true || sub.ScheduledCancellationAt != null || sub.DelayedCancelAt != null)
            throw new BillingException(409, "The subscription is scheduled to cancel, so it would not be billed on that date.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        DateTimeOffset when;
        if (DateOnly.TryParseExact(nextBillingAt.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            when = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);   // noon, in the site's zone
        else if (!DateTimeOffset.TryParse(nextBillingAt.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out when))
            throw new BillingException(400, "nextBillingAt must be a date (yyyy-MM-dd) or an ISO-8601 timestamp.");

        if (when <= DateTimeOffset.UtcNow) throw new BillingException(422, "The next billing date must be in the future.");
        if (sub.ExpiresAt != null && sub.ExpiresAt <= when)
            throw new BillingException(409, "The subscription expires before that date, so it would not be billed on it.");

        await Write(
            async () => (await _client.Subscriptions.UpdateSubscription(new RSub.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { NextBillingAt = when } }
            }, null, t)).Subscription,
            () => SettleAsync(id, x => x.CurrentPeriodEndsAt?.UtcDateTime == when.UtcDateTime, t));

        var after = await ReadSubscriptionAsync(id, t);
        if (after.CurrentPeriodEndsAt?.UtcDateTime != when.UtcDateTime && after.NextAssessmentAt?.UtcDateTime != when.UtcDateTime)
            throw new BillingException(502, "Maxio did not apply the requested next billing date.");
        return await ToDtoAsync(after, t);
    }, ct);

    // ---------------------------------------------------------------- plumbing

    private async Task<M.Subscription?> SettleAsync(int id, Func<M.Subscription, bool> reached, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct);
        return reached(sub) ? sub : null;
    }

    /// <summary>
    /// A write whose connection fails may still have landed: re-read Maxio (settle) before answering.
    /// </summary>
    private async Task<T?> Write<T>(Func<Task<T?>> call, Func<Task<T?>> settle) where T : class
    {
        try
        {
            return await call();
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("A Maxio write lost its connection ({Type}); re-reading to settle the outcome.", ex.GetType().Name);
            T? found = null;
            try { found = await settle(); }
            catch (Exception inner) when (inner is SdkException or BillingException) { /* still unknown */ }
            if (found != null) return found;
            throw new BillingException(502, "The billing system did not answer and the outcome of the request is unknown; check the subscription before retrying.", ex);
        }
    }

    private async Task<TResult> Guard<TResult>(Func<CancellationToken, Task<TResult>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing system timed out.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied.");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The request took too long.", ex);
        }
    }

    private BillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered HTTP {Status} for {Method} {Path}", status, ex.Method, ex.RequestUri?.AbsolutePath);
        if (ex is ResponseDeserializationException)
            return new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        var reason = Reason(ex);
        return status switch
        {
            404 => new BillingException(404, "Not found at the billing system.", ex),
            422 or 400 => new BillingException(422, reason ?? "The billing system refused the request.", ex),
            401 or 403 => new BillingException(502, "The billing system is not available.", ex),
            429 => new BillingException(503, "The billing system is busy; try again later.", ex),
            _ => new BillingException(502, "The billing system failed to process the request.", ex),
        };
    }

    private static string? Reason(ApiException ex)
    {
        static string? Join(IEnumerable<string> l) => string.Join("; ", l) is { Length: > 0 } s ? s : null;
        switch (ex)
        {
            case ApiException<RawError> r: return Trim(r.Error.ReadAsString());
            case ApiException<E.CreateProductError> e: return e.Error.TryGetErrorListResponse1(out var a1) ? Join(a1.Errors) : null;
            case ApiException<E.CreateProductFamilyError> e: return e.Error.TryGetErrorListResponse1(out var a2) ? Join(a2.Errors) : null;
            case ApiException<E.CreateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var a3) ? Join(a3.Errors) : null;
            case ApiException<E.UpdateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var a4) ? Join(a4.Errors) : null;
            case ApiException<E.PauseSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var a5) ? Join(a5.Errors) : null;
            case ApiException<E.ResumeSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var a6) ? Join(a6.Errors) : null;
            case ApiException<E.ReactivateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var a7) ? Join(a7.Errors) : null;
            case ApiException<E.MigrateSubscriptionProductError> e: return e.Error.TryGetErrorListResponse1(out var a8) ? Join(a8.Errors) : null;
            case ApiException<E.CreateProductCurrencyPricesError> e:
                return e.Error.TryGetErrorArrayMapResponse1(out var m) && m.Errors != null
                    ? Trim(string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"))) : null;
            default: return null;
        }
    }

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Length > 300 ? s[..300] : s;
}
