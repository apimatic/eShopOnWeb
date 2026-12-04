using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio-backed billing behaviour. Maxio is the system of record: the shopper's Maxio customer
/// is found by <c>reference</c> = JWT user name, plans are the non-archived products in the
/// brand product families this app creates, and every subscription is checked against that customer.
/// </summary>
public class BillingService
{
    private const string FamilyHandlePrefix = "eshop-brand-";
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, UserManager<ApplicationUser> users,
        ILogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public Task<PlanListResponse> ListPlans(CancellationToken ct) => Bounded(async t =>
    {
        var (plans, truncated) = await OfferedPlans(t);
        return new PlanListResponse(plans.Select(p => p.Dto).ToList(), truncated);
    }, ct);

    public Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is null || request.MonthlyPrice <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        var cents = ToCents(request.MonthlyPrice.Value, "monthlyPrice");
        if (request.Brand is null) throw new BillingException(400, "brand is required (a catalog brand id).");
        var brand = await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == request.Brand, t);
        if (brand is null) throw new BillingException(400, $"brand {request.Brand} is not a brand of the catalog.");

        var handle = Slug(request.Name!);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var familyId = await EnsureFamily(brand.Id, brand.Brand, t);

        var product = await Claimed($"plan:{handle}", "a plan with this name is already being created.", async () =>
        {
            var body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = request.Name!.Trim(),
                    Description = request.Name.Trim(),
                    PriceInCents = cents,
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    Handle = handle,
                    RequireCreditCard = false,
                },
            };
            var created = await Write(
                () => _client.Products.CreateProduct(new Req.Products.CreateProductRequest { ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture), Body = body }, cancellationToken: t),
                () => Find(() => _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t)));
            return created.Product;
        }, t);

        var currency = (await Translate(() => _client.Sites.ReadSite(cancellationToken: t))).Site.Currency;
        return new PlanDto(product.Id ?? 0, product.Handle ?? handle, product.Name ?? request.Name!, brand.Id, brand.Brand,
            (product.PriceInCents ?? cents) / 100m, currency);
    }, ct);

    public Task<PlanDto> AddCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct) => Bounded(async t =>
    {
        var (plans, _) = await OfferedPlans(t);
        var plan = plans.FirstOrDefault(p => p.Dto.Id == planId) ?? throw new BillingException(404, $"plan {planId} not found.");
        if (string.IsNullOrWhiteSpace(request.Currency)) throw new BillingException(400, "currency is required.");
        if (request.Price is null || request.Price <= 0) throw new BillingException(400, "price must be greater than zero.");
        var site = (await Translate(() => _client.Sites.ReadSite(cancellationToken: t))).Site;
        var currency = request.Currency!.Trim().ToUpperInvariant();
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the site's primary currency; the plan price is already in it.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is not a currency defined on the billing site.");
        var pricePointId = plan.DefaultPricePointId ?? throw new BillingException(502, "plan has no default price point.");

        var units = request.Price.Value;
        if (units != decimal.Truncate(units)) throw new BillingException(400, "price must be a whole number of currency units.");

        return await Claimed($"currency:{planId}:{currency}", "this currency price is already being set.", async () =>
        {
            var body = new CreateProductCurrencyPricesRequest
            {
                CurrencyPrices = new List<CreateProductCurrencyPrice>
                {
                    new() { Currency = currency, Price = (int)units, Role = CurrencyPriceRole.Baseline },
                },
            };
            Task<ProductPricePointResponse> ReadBack() => _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: t);

            await Write(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest { ProductPricePointId = pricePointId, Body = body }, cancellationToken: t),
                async () =>
                {
                    var pp = await ReadBack();
                    return pp.PricePoint.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)) == true
                        ? new CurrencyPricesResponse { CurrencyPrices = pp.PricePoint.CurrencyPrices! }
                        : null;
                });
            var read = (await Translate(ReadBack)).PricePoint.CurrencyPrices ?? new List<CurrencyPrice>();
            return plan.Dto with
            {
                CurrencyPrices = read.Select(c => new CurrencyPriceDto(c.Currency ?? "", c.FormattedPrice)).ToList(),
            };
        }, t);
    }, ct);

    // ------------------------------------------------------------ subscriptions

    public Task<SubscriptionDto> Subscribe(string user, SubscribeRequest request, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle)) throw new BillingException(400, "planHandle is required.");
        var plan = await RequireOfferedPlan(request.PlanHandle!, t);
        var customerId = await EnsureCustomer(user, t);
        var site = (await Translate(() => _client.Sites.ReadSite(cancellationToken: t))).Site;
        // No card details: the collection method is chosen explicitly from the site's architecture.
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var sub = await Claimed($"subscribe:{user}:{plan.Dto.Handle}", "a subscribe to this plan is already in progress.", async () =>
        {
            var reference = $"eshop-{Guid.NewGuid():N}";
            var body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Dto.Handle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = method,
                    Reference = reference,
                },
            };
            var created = await Write(
                () => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest { Body = body }, cancellationToken: t),
                () => Find(() => _client.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: t)));
            return created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        }, t);
        return await ToDto(sub, site, t);
    }, ct);

    public Task<SubscriptionDto> GetSubscription(string user, int id, CancellationToken ct) => Bounded(async t =>
    {
        var sub = await Owned(user, id, t);
        return await ToDto(sub, null, t);
    }, ct);

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) => StatusChange(user, id, ct,
        t => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
        s => s.State == SubscriptionState.OnHold, "paused");

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) => StatusChange(user, id, ct,
        t => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
        s => s.State != SubscriptionState.OnHold, "resumed");

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) => StatusChange(user, id, ct,
        t => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
        s => s.State == SubscriptionState.Canceled, "cancelled");

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) => StatusChange(user, id, ct,
        t => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            // explicit: no trial, and the balance the shopper owes is carried over, not forgiven
            Body = new ReactivateSubscriptionRequest { IncludeTrial = false, PreserveBalance = true },
        }, cancellationToken: t),
        s => s.State != SubscriptionState.Canceled, "restarted");

    // `reached` is the target-state test; for pause/cancel it is also "already done" (409), for resume/restart
    // the precondition is the opposite state, which Maxio itself refuses with a 422 reason.
    private Task<SubscriptionDto> StatusChange(string user, int id, CancellationToken ct,
        Func<CancellationToken, Task<SubscriptionResponse>> call, Func<Subscription, bool> reached, string past) => Bounded(async t =>
    {
        var current = await Owned(user, id, t);
        if (reached(current))
            throw new BillingException(409, $"the subscription is already {past} (state: {current.State}).");
        var response = await Write(() => call(t), async () =>
        {
            var again = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
            return again.Subscription != null && reached(again.Subscription) ? again : null;
        });
        return await ToDto(response.Subscription ?? throw new BillingException(502, "Maxio returned no subscription."), null, t);
    }, ct);

    public Task<SubscriptionDto> Switch(string user, int id, SwitchRequest request, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle)) throw new BillingException(400, "planHandle is required.");
        var plan = await RequireOfferedPlan(request.PlanHandle!, t);
        var current = await Owned(user, id, t);
        if (string.Equals(current.Product?.Handle, plan.Dto.Handle, StringComparison.Ordinal))
            throw new BillingException(409, "the subscription is already on this plan.");

        var updated = await Claimed($"switch:{id}", "a plan switch for this subscription is already in progress.", async () =>
        {
            var body = new UpdateSubscriptionRequest
            {
                Subscription = new UpdateSubscription
                {
                    ProductHandle = plan.Dto.Handle,
                    ProductPricePointId = plan.DefaultPricePointId,
                    ProductChangeDelayed = false,
                    DeferSignup = null,
                },
            };
            Task<SubscriptionResponse> ReadAgain() => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
            await Write(
                () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest { SubscriptionId = id, Body = body }, cancellationToken: t),
                async () => { var r = await ReadAgain(); return r.Subscription?.Product?.Handle == plan.Dto.Handle ? r : null; });
            var read = (await Translate(ReadAgain)).Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
            if (read.Product?.Handle != plan.Dto.Handle)
                throw new BillingException(422, "Maxio did not move the subscription onto the new plan.");
            return read;
        }, t);
        return await ToDto(updated, null, t);
    }, ct);

    public Task<UsageDayResponse> GetUsage(string user, int id, string? date, CancellationToken ct) => Bounded(async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        var sub = await Owned(user, id, t);
        var offset = SiteOffset(sub);
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var until = since.AddDays(1);

        var components = await Translate(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));
        var metered = components
            .Select(c => c.Component)
            .Where(c => c != null && c.ComponentId != null && c.ArchivedAt == null && c.Kind == ComponentKind.MeteredComponent)
            .ToList();

        var entries = new List<UsageEntryDto>();
        var truncated = false;
        foreach (var comp in metered)
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var usages = await Translate(() => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: t));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u?.CreatedAt is not { } at) continue;
                    var local = at.ToOffset(offset);
                    if (DateOnly.FromDateTime(local.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.Id, comp.ComponentHandle ?? "", comp.ComponentId, Quantity(u.Quantity), u.Memo, local));
                }
                if (usages.Count < PerPage) break;
            }
        }
        return new UsageDayResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), entries, truncated);
    }, ct);

    public Task<SubscriptionDto> SetNextBillingDate(int id, NextBillingDateRequest request, CancellationToken ct) => Bounded(async t =>
    {
        if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        var sub = (await Find(() => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)))?.Subscription
            ?? throw new BillingException(404, $"subscription {id} not found.");
        var offset = SiteOffset(sub);
        // Noon on the picked calendar day in the site's own zone: the same day however the instant is read.
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        var body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at, DeferSignup = null } };
        Task<SubscriptionResponse> ReadAgain() => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
        bool Matches(Subscription s) => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.ToOffset(offset).DateTime) == day;
        await Write(
            () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest { SubscriptionId = id, Body = body }, cancellationToken: t),
            async () => { var r = await ReadAgain(); return r.Subscription != null && Matches(r.Subscription) ? r : null; });
        var read = (await Translate(ReadAgain)).Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        return await ToDto(read, null, t);
    }, ct);

    // ---------------------------------------------------------------- helpers

    private sealed record OfferedPlan(PlanDto Dto, int? DefaultPricePointId);

    private async Task<(List<OfferedPlan> Plans, bool Truncated)> OfferedPlans(CancellationToken t)
    {
        var brands = await _db.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, t);
        var currency = (await Translate(() => _client.Sites.ReadSite(cancellationToken: t))).Site.Currency;
        var result = new List<OfferedPlan>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var products = await Translate(() => _client.Products.ListProducts(new Req.Products.ListProductsRequest
            {
                Page = page,
                PerPage = PerPage,
                IncludeArchived = false,
            }, cancellationToken: t));
            foreach (var p in products.Select(x => x.Product))
            {
                var fam = p?.ProductFamily?.Handle;
                if (p is null || p.ArchivedAt != null || fam is null || !fam.StartsWith(FamilyHandlePrefix, StringComparison.Ordinal)) continue;
                if (!int.TryParse(fam.AsSpan(FamilyHandlePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var brandId)) continue;
                if (!brands.TryGetValue(brandId, out var brandName)) continue; // brand no longer in the catalog
                result.Add(new OfferedPlan(
                    new PlanDto(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", brandId, brandName, (p.PriceInCents ?? 0) / 100m, currency),
                    p.DefaultProductPricePointId));
            }
            if (products.Count < PerPage) break;
        }
        return (result, truncated);
    }

    private async Task<OfferedPlan> RequireOfferedPlan(string handle, CancellationToken t)
    {
        var (plans, _) = await OfferedPlans(t);
        return plans.FirstOrDefault(p => p.Dto.Handle == handle.Trim())
            ?? throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    private async Task<int> EnsureFamily(int brandId, string brandName, CancellationToken t)
    {
        var handle = FamilyHandlePrefix + brandId.ToString(CultureInfo.InvariantCulture);
        async Task<ProductFamily?> Lookup()
        {
            var families = await Translate(() => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t));
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle);
        }
        var found = await Lookup();
        if (found?.Id is int existing) return existing;

        return await Claimed($"family:{brandId}", "the brand's plan family is being created; retry shortly.", async () =>
        {
            var again = await Lookup();
            if (again?.Id is int id) return id;
            var body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } };
            var created = await Write(
                () => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest { Body = body }, cancellationToken: t),
                async () => { var f = await Lookup(); return f == null ? null : new ProductFamilyResponse { ProductFamily = f }; });
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned no product family.");
        }, t);
    }

    private async Task<int> EnsureCustomer(string user, CancellationToken t)
    {
        async Task<Customer?> Lookup() => (await Find(() => _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t)))?.Customer;
        var existing = await Lookup();
        if (existing?.Id is int id) return id;

        var account = await _users.FindByNameAsync(user) ?? throw new BillingException(404, "user not found.");
        var email = account.Email ?? account.UserName ?? user;
        var local = email.Split('@')[0];
        return await Claimed($"customer:{user}", "your billing profile is being created; retry shortly.", async () =>
        {
            var again = await Lookup();
            if (again?.Id is int cid) return cid;
            var body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = user },
            };
            var created = await Write(
                () => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest { Body = body }, cancellationToken: t),
                async () => { var c = await Lookup(); return c == null ? null : new CustomerResponse { Customer = c }; });
            return created.Customer.Id ?? throw new BillingException(502, "Maxio returned no customer id.");
        }, t);
    }

    /// <summary>The subscription, provided it belongs to the caller's Maxio customer. Otherwise 404.</summary>
    private async Task<Subscription> Owned(string user, int id, CancellationToken t)
    {
        var notFound = new BillingException(404, $"subscription {id} not found.");
        var customer = (await Find(() => _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t)))?.Customer;
        if (customer?.Id is null) throw notFound;
        var sub = (await Find(() => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)))?.Subscription;
        if (sub?.Customer?.Id != customer.Id) throw notFound;
        return sub;
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, Site? site, CancellationToken t)
    {
        var paid = await IsPaid(s, site, t);
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, paid, s.BalanceInCents,
            s.CurrentPeriodEndsAt, s.CanceledAt, s.CreatedAt);
    }

    /// <summary>Paid = the shopper owes nothing. An unknown balance is an error, never a guessed "paid".</summary>
    private async Task<bool> IsPaid(Subscription s, Site? site, CancellationToken t)
    {
        if (s.BalanceInCents is null) throw new BillingException(502, "the subscription balance is unavailable.");
        if (s.BalanceInCents > 0) return false;
        site ??= (await Translate(() => _client.Sites.ReadSite(cancellationToken: t))).Site;
        if (site.RelationshipInvoicingEnabled != true) return true;

        var id = s.Id ?? throw new BillingException(502, "subscription has no id.");
        for (var page = 1; page <= MaxPages; page++)
        {
            var list = await Translate(() => _client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest
            {
                SubscriptionId = id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: t));
            foreach (var inv in list.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            if (list.Invoices.Count < PerPage) return true;
        }
        throw new BillingException(502, "could not confirm the balance: too many open invoices to check.");
    }

    private static TimeSpan SiteOffset(Subscription s) =>
        (s.CreatedAt ?? throw new BillingException(502, "the site's time zone could not be determined.")).Offset;

    private static decimal? Quantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q is null) return null;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    private static long ToCents(decimal price, string field)
    {
        var cents = price * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, $"{field} can have at most 2 decimal places.");
        return (long)cents;
    }

    private static string Slug(string name) =>
        Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    // ------------------------------------------------------ claims & plumbing

    /// <summary>claim (primary-key insert) -> write -> release. A second concurrent caller gets 409.</summary>
    private async Task<T> Claimed<T>(string key, string conflictMessage, Func<Task<T>> write, CancellationToken t)
    {
        try
        {
            _db.BillingClaims.Add(new BillingClaim { Key = key });
            await _db.SaveChangesAsync(t);
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, conflictMessage);
        }
        try
        {
            return await write();
        }
        finally
        {
            _db.ChangeTracker.Clear();
            var row = await _db.BillingClaims.FindAsync(new object[] { key }, CancellationToken.None);
            if (row != null)
            {
                _db.BillingClaims.Remove(row);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Runs a write. If the connection fails (or a 2xx body is unreadable) the write may have landed:
    /// settle it by re-reading Maxio; null from <paramref name="settle"/> means it did not land.
    /// </summary>
    private async Task<T> Write<T>(Func<Task<T>> write, Func<Task<T?>> settle) where T : class
    {
        try
        {
            return await Translate(write);
        }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException
            || ex.InnerException is ResponseDeserializationException { StatusCode: >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices })
        {
            _logger.LogWarning("Maxio write outcome unknown ({Kind}); re-reading to settle.", ex.InnerException!.GetType().Name);
            T? settled;
            try { settled = await Translate(settle); }
            catch (BillingException) { throw new BillingException(502, "the outcome of the request is unknown; check before retrying.", ex); }
            return settled ?? throw new BillingException(502, "the request could not be completed; the billing provider did not apply it.", ex);
        }
    }

    /// <summary>Read that treats a Maxio 404 as "not there".</summary>
    private async Task<T?> Find<T>(Func<Task<T>> read) where T : class
    {
        try { return await Translate(read); }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "billing service did not answer in time.");
        }
    }

    private async Task<T> Translate<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            var mapped = Map(ex);
            if (mapped.StatusCode >= 500) _logger.LogError(ex, "Maxio call failed");
            else _logger.LogWarning("Maxio refused a call: {Status} {Reason}", mapped.StatusCode, mapped.Message);
            throw mapped;
        }
    }

    private static BillingException Map(SdkException ex)
    {
        switch (ex)
        {
            case SdkTimeoutException: return new BillingException(504, "billing provider did not answer in time.", ex);
            case SdkConnectionException: return new BillingException(502, "billing provider unreachable.", ex);
            case AuthSchemeException: return new BillingException(502, "billing provider unavailable.", ex);
            case ResponseDeserializationException r:
                return new BillingException((int)r.StatusCode is >= 200 and < 300 ? 502 : Caller((int)r.StatusCode),
                    "billing provider returned a response that could not be processed.", ex);
            case ApiException api:
                var reasons = Reasons(api);
                var status = Caller((int)api.StatusCode);
                var msg = reasons.Count > 0 ? string.Join("; ", reasons)
                    : status == 404 ? "not found." : status >= 500 ? "billing provider unavailable." : $"billing provider refused the request (HTTP {(int)api.StatusCode}).";
                return new BillingException(status, msg, ex);
            default:
                return new BillingException(502, "billing provider error.", ex);
        }
    }

    // 400/404/409/422 are the caller's to fix; auth, quota and anything unknown are ours (5xx).
    private static int Caller(int code) => code is 400 or 404 or 409 or 422 ? code : code == 429 ? 503 : 502;

    private static List<string> Reasons(ApiException api)
    {
        IEnumerable<string>? list = null;
        switch (api)
        {
            case ApiException<CreateProductError> e when e.Error.TryGetErrorListResponse1(out var b): list = b.Errors; break;
            case ApiException<CreateProductFamilyError> e when e.Error.TryGetErrorListResponse1(out var b): list = b.Errors; break;
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var b): list = b.Errors; break;
            case ApiException<UpdateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var b): list = b.Errors; break;
            case ApiException<PauseSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var b): list = b.Errors; break;
            case ApiException<ResumeSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var b): list = b.Errors; break;
            case ApiException<ReactivateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var b): list = b.Errors; break;
            case ApiException<CreateProductCurrencyPricesError> e when e.Error.TryGetErrorArrayMapResponse1(out var b) && b.Errors != null:
                list = b.Errors.Select(kv => $"{kv.Key}: {kv.Value}"); break;
        }
        return list?.Where(s => !string.IsNullOrWhiteSpace(s)).ToList() ?? new List<string>();
    }
}
