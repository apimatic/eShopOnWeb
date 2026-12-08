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
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Subscription billing on top of Maxio (the system of record; nothing is mirrored locally).</summary>
public class BillingService : BillingCore
{
    private const string FAMILY_PREFIX = "eshop-brand-";
    private const int PAGE = 200;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };   // every write: the SDK never resends it

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands,
        ILogger<BillingService> log) : base(db, log)
    {
        _client = client;
        _brands = brands;
    }

    // =====================================================================================
    // 1. Plans
    // =====================================================================================

    public async Task<List<PlanDto>> ListPlans(CancellationToken aborted)
    {
        using var cts = Deadline(aborted);
        return await OfferedPlans(cts.Token);
    }

    private async Task<List<PlanDto>> OfferedPlans(CancellationToken ct)
    {
        var site = await Read(t => _client.Sites.ReadSite(cancellationToken: t), ct);
        var currency = site.Site.Currency;
        var brandNames = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);
        var families = await Read(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);

        var plans = new List<PlanDto>();
        foreach (var family in families.Select(f => f.ProductFamily).Where(f => f?.Id != null && f.ArchivedAt == null
                     && f.Handle != null && f.Handle.StartsWith(FAMILY_PREFIX, StringComparison.Ordinal)))
        {
            if (!int.TryParse(family!.Handle![FAMILY_PREFIX.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var brandId))
                continue;
            for (var page = 1; ; page++)
            {
                if (page > 50) throw new BillingException(502, "The plan list is incomplete; try again.");
                var p = page;
                var products = await Read(t => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest { ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture), Page = p, PerPage = PAGE },
                    cancellationToken: t), ct);
                foreach (var pr in products.Select(x => x.Product).Where(x => x.ArchivedAt == null && x.Id != null && x.Handle != null))
                {
                    plans.Add(new PlanDto
                    {
                        Id = pr.Id!.Value,
                        Handle = pr.Handle!,
                        Name = pr.Name ?? pr.Handle!,
                        Description = pr.Description,
                        MonthlyPrice = (pr.PriceInCents ?? 0) / 100m,
                        Currency = currency,
                        BrandId = brandId,
                        Brand = brandNames.GetValueOrDefault(brandId)
                    });
                }
                if (products.Count < PAGE) break;
            }
        }
        return plans;
    }

    // =====================================================================================
    // 8. New plans (staff)
    // =====================================================================================

    public async Task<PlanDto> CreatePlan(CreatePlanRequestBody body, CancellationToken aborted)
    {
        var name = body.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100) throw new BillingException(400, "A plan name (1-100 characters) is required.");
        if (body.Price <= 0 || decimal.Round(body.Price, 2) != body.Price) throw new BillingException(400, "The monthly price must be above zero with at most two decimals.");
        var cents = (long)(body.Price * 100m);

        var brand = await _brands.GetByIdAsync(body.BrandId, aborted);
        if (brand == null) throw new BillingException(400, $"Brand {body.BrandId} is not in the catalog.");

        var slug = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");
        var handle = $"eshop-{brand.Id}-{slug}";
        if (handle.Length > 60) handle = handle[..60].TrimEnd('-');
        var familyHandle = FAMILY_PREFIX + brand.Id.ToString(CultureInfo.InvariantCulture);

        using var cts = Deadline(aborted);
        var ct = cts.Token;

        var family = await FindFamily(familyHandle, ct);
        if (family == null)
        {
            var created = await Write($"family:{brand.Id}", null,
                t => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle, Description = $"Plans of brand {brand.Brand}" }
                    }
                }, NoRetry, t),
                async (_, t) =>
                {
                    var f = await FindFamily(familyHandle, t);
                    return f == null ? null : new ProductFamilyResponse { ProductFamily = f };
                }, ct);
            family = created.ProductFamily;
        }
        if (family?.Id == null) throw new BillingException(502, "The billing provider returned no product family.");
        if (family.ArchivedAt != null) throw new BillingException(409, $"The product family for brand {brand.Id} is archived.");

        if (await ReadOrNull(t => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct) != null)
            throw new BillingException(409, "A plan with this name already exists for the brand.");

        var familyId = family.Id.Value.ToString(CultureInfo.InvariantCulture);
        var description = string.IsNullOrWhiteSpace(body.Description) ? name : body.Description.Trim();
        var product = await Write($"plan:{handle}", null,
            t => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId,
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name,
                        Handle = handle,
                        Description = description,
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month
                    }
                }
            }, NoRetry, t),
            async (_, t) =>
            {
                var r = await ReadOrNull(x => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: x), t);
                var p = r?.Product;
                return p != null && p.Name == name && p.PriceInCents == cents && p.ProductFamily?.Handle == familyHandle ? r : null;
            }, ct);

        var site = await Read(t => _client.Sites.ReadSite(cancellationToken: t), ct);
        var pr = product.Product;
        return new PlanDto
        {
            Id = pr.Id ?? 0, Handle = pr.Handle ?? handle, Name = pr.Name ?? name, Description = pr.Description,
            MonthlyPrice = (pr.PriceInCents ?? cents) / 100m, Currency = site.Site.Currency, BrandId = brand.Id, Brand = brand.Brand
        };
    }

    private async Task<ProductFamily?> FindFamily(string handle, CancellationToken ct)
    {
        var all = await Read(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
        return all.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle);
    }

    // =====================================================================================
    // 9. Price in another currency (staff)
    // =====================================================================================

    public async Task<object> CreateCurrencyPrice(int planId, CurrencyPriceRequestBody body, CancellationToken aborted)
    {
        var currency = body.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || !Regex.IsMatch(currency, "^[A-Z]{3}$")) throw new BillingException(400, "currency must be a three-letter code.");
        if (body.Price <= 0) throw new BillingException(400, "price must be above zero.");
        // CreateProductCurrencyPrice.Price is an int in the SDK; the app sends whole currency units.
        if (decimal.Round(body.Price) != body.Price || body.Price > int.MaxValue)
            throw new BillingException(400, "price must be a whole number of currency units.");
        var price = (int)body.Price;

        using var cts = Deadline(aborted);
        var ct = cts.Token;

        var product = (await Read(t => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t), ct)).Product;
        if (product.ArchivedAt != null || product.ProductFamily?.Handle == null
            || !product.ProductFamily.Handle.StartsWith(FAMILY_PREFIX, StringComparison.Ordinal))
            throw new BillingException(404, "No such plan.");
        if (product.DefaultProductPricePointId == null) throw new BillingException(422, "The plan has no price point.");
        var pricePointId = product.DefaultProductPricePointId.Value;

        var site = (await Read(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the site's own currency; the plan's monthly price already covers it.");
        var allowed = site.NonPrimaryCurrencies ?? new List<string>();
        // When the site lists its other currencies, a currency outside the list is refused here; an empty list is
        // left to Maxio, which refuses a currency the site does not define (relayed as 422 with its reason).
        if (allowed.Count > 0 && !allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"currency must be one of: {string.Join(", ", allowed)}.");

        async Task<CurrencyPrice?> Existing(CancellationToken t)
        {
            var pp = await Read(x => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true
            }, cancellationToken: x), t);
            return pp.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }

        if (await Existing(ct) != null) throw new BillingException(409, $"The plan already has a {currency} price.");

        var result = await Write($"currency:{planId}:{currency}", null,
            t => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = currency, Price = price, Role = CurrencyPriceRole.Baseline } }
                }
            }, NoRetry, t),
            async (_, t) =>
            {
                var c = await Existing(t);
                return c != null && c.Price == price ? new CurrencyPricesResponse { CurrencyPrices = new[] { c } } : null;
            }, ct);

        var made = result.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        return new { PlanId = planId, Currency = currency, Price = made?.Price ?? price };
    }

    // =====================================================================================
    // 2. Subscribe
    // =====================================================================================

    public async Task<SubscriptionDto> Subscribe(string identity, SubscribeRequestBody body, CancellationToken aborted)
    {
        var handle = body.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(handle)) throw new BillingException(400, "planHandle is required.");

        using var cts = Deadline(aborted);
        var ct = cts.Token;

        var plans = await OfferedPlans(ct);
        if (!plans.Any(p => p.Handle == handle)) throw new BillingException(400, "That plan is not offered.");

        var site = (await Read(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var customerId = await EnsureCustomer(identity, ct);

        var current = await Read(t => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t), ct);
        if (current.Select(s => s.Subscription).Any(s => s.Product?.Handle == handle && s.State != null
                && !s.State.Is(SubscriptionState.Canceled) && !s.State.Is(SubscriptionState.Expired)))
            throw new BillingException(409, "You already have a subscription to that plan.");

        var reference = "eshop:" + Guid.NewGuid().ToString("N");
        async Task<SubscriptionResponse?> Find(string? r, CancellationToken t)
        {
            if (r == null) return null;
            var found = await ReadOrNull(x => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = r }, cancellationToken: x), t);
            if (found != null) return found;
            var list = await Read(x => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: x), t);
            return list.FirstOrDefault(s => s.Subscription.Reference == r);
        }

        var created = await Write($"subscribe:{identity}:{handle}", reference,
            t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                        Reference = reference
                    }
                }
            }, NoRetry, t),
            Find, ct);
        return ToDto(created.Subscription, null);
    }

    private async Task<int> EnsureCustomer(string identity, CancellationToken ct)
    {
        var existing = await ReadOrNull(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = identity }, cancellationToken: t), ct);
        if (existing?.Customer.Id != null && existing.Customer.Reference == identity) return existing.Customer.Id.Value;

        if (!identity.Contains('@')) throw new BillingException(400, "Your account has no e-mail address, which billing requires.");
        var local = identity[..identity.IndexOf('@')];

        var created = await Write($"customer:{identity}", null,
            t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local.Length == 0 ? "Shopper" : local, LastName = "Shopper", Email = identity, Reference = identity }
                }
            }, NoRetry, t),
            (_, t) => ReadOrNull(x => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = identity }, cancellationToken: x), t),
            ct);
        return created.Customer.Id ?? throw new BillingException(502, "The billing provider returned no customer id.");
    }

    // =====================================================================================
    // 3. Subscription page
    // =====================================================================================

    public async Task<SubscriptionDto> GetSubscription(string identity, int id, CancellationToken aborted)
    {
        using var cts = Deadline(aborted);
        var ct = cts.Token;
        var sub = await Owned(identity, id, ct);
        var paid = await IsPaid(sub, ct);
        return ToDto(sub, paid);
    }

    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is > 0) return false;
        if (sub.State != null && (sub.State.Is(SubscriptionState.PastDue) || sub.State.Is(SubscriptionState.Unpaid) || sub.State.Is(SubscriptionState.SoftFailure)))
            return false;

        foreach (var status in new[] { InvoiceStatus.Open, InvoiceStatus.Pending, InvoiceStatus.Processing })
        {
            for (var page = 1; ; page++)
            {
                if (page > 50) throw new BillingException(502, "Cannot determine whether the subscription is paid; try again.");
                var p = page;
                var list = await Read(t => _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = sub.Id, Status = status, Page = p, PerPage = PAGE
                }, cancellationToken: t), ct);
                foreach (var inv in list.Invoices)
                {
                    if (inv.DueAmount == null) continue;
                    if (!decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due))
                        throw new BillingException(502, "Cannot determine whether the subscription is paid; try again.");
                    if (due > 0) return false;
                }
                if (list.Invoices.Count < PAGE) break;
            }
        }
        return true;
    }

    // =====================================================================================
    // 4 + 5. Pause / resume / cancel / restart
    // =====================================================================================

    private static bool StateIs(Subscription s, params SubscriptionState[] states) =>
        s.State != null && states.Any(x => s.State.Is(x));

    private async Task<SubscriptionDto> StateChange(string identity, int id, string verb,
        Func<Subscription, bool> allowed, string refusal,
        Func<CancellationToken, Task<SubscriptionResponse>> call, Func<Subscription, bool> done, CancellationToken aborted)
    {
        using var cts = Deadline(aborted);
        var ct = cts.Token;
        var sub = await Owned(identity, id, ct);
        if (!allowed(sub)) throw new BillingException(409, refusal + $" (current state: {sub.State?.Value ?? "unknown"}).");

        var result = await Write($"sub:{id}", null, call,
            async (_, t) =>
            {
                var r = await ReadOrNull(x => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: x), t);
                return r?.Subscription != null && done(r.Subscription) ? r : null;
            }, ct);
        return ToDto(result.Subscription, null);
    }

    public Task<SubscriptionDto> Pause(string identity, int id, CancellationToken aborted) =>
        StateChange(identity, id, "pause",
            s => StateIs(s, SubscriptionState.Active, SubscriptionState.Trialing),
            "Only an active or trialing subscription can be paused",
            t => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            s => StateIs(s, SubscriptionState.OnHold), aborted);

    public Task<SubscriptionDto> Resume(string identity, int id, CancellationToken aborted) =>
        StateChange(identity, id, "resume",
            s => StateIs(s, SubscriptionState.OnHold),
            "Only a paused subscription can be resumed",
            t => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            s => StateIs(s, SubscriptionState.Active, SubscriptionState.Trialing), aborted);

    public Task<SubscriptionDto> Cancel(string identity, int id, CancellationToken aborted) =>
        StateChange(identity, id, "cancel",
            s => StateIs(s, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.OnHold, SubscriptionState.PastDue,
                SubscriptionState.Unpaid, SubscriptionState.SoftFailure, SubscriptionState.TrialEnded, SubscriptionState.Assessing),
            "This subscription cannot be cancelled",
            t => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            s => StateIs(s, SubscriptionState.Canceled), aborted);

    public Task<SubscriptionDto> Restart(string identity, int id, CancellationToken aborted) =>
        StateChange(identity, id, "restart",
            s => StateIs(s, SubscriptionState.Canceled),
            "Only a cancelled subscription can be restarted",
            t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) }
            }, NoRetry, t),
            s => StateIs(s, SubscriptionState.Active, SubscriptionState.Trialing), aborted);

    // =====================================================================================
    // 6. Switch plan
    // =====================================================================================

    public async Task<SubscriptionDto> Switch(string identity, int id, SwitchRequestBody body, CancellationToken aborted)
    {
        var handle = body.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(handle)) throw new BillingException(400, "planHandle is required.");

        using var cts = Deadline(aborted);
        var ct = cts.Token;
        var sub = await Owned(identity, id, ct);

        var plans = await OfferedPlans(ct);
        if (!plans.Any(p => p.Handle == handle)) throw new BillingException(400, "That plan is not offered.");
        if (StateIs(sub, SubscriptionState.Pending, SubscriptionState.FailedToCreate, SubscriptionState.AwaitingSignup))
            throw new BillingException(409, $"A subscription in state {sub.State?.Value} cannot be switched.");
        if (sub.Product?.Handle == handle) throw new BillingException(409, "The subscription is already on that plan.");

        var result = await Write($"sub:{id}", null,
            t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
            }, NoRetry, t),
            async (_, t) =>
            {
                var r = await ReadOrNull(x => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: x), t);
                return r?.Subscription?.Product?.Handle == handle ? r : null;
            }, ct);

        if (result.Subscription.Product?.Handle != handle)
        {
            var again = await Read(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);
            if (again.Subscription?.Product?.Handle != handle)
                throw new BillingException(502, "The billing provider did not move the subscription to the new plan.");
            return ToDto(again.Subscription, null);
        }
        return ToDto(result.Subscription, null);
    }

    // =====================================================================================
    // 7. Usage for a day
    // =====================================================================================

    public async Task<UsageDto> Usage(string identity, int id, string? date, CancellationToken aborted)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a calendar date formatted YYYY-MM-DD.");

        using var cts = Deadline(aborted);
        var ct = cts.Token;
        await Owned(identity, id, ct);

        var comps = await Read(t => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);
        var result = new UsageDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

        foreach (var c in comps.Select(x => x.Component).Where(x => x.ComponentId != null && x.Kind != null && x.Kind.Is(ComponentKind.MeteredComponent)))
        {
            var dto = new UsageComponentDto { ComponentId = c.ComponentId!.Value, Handle = c.ComponentHandle, Name = c.Name, UnitName = c.UnitName };
            for (var page = 1; ; page++)
            {
                if (page > 100) throw new BillingException(502, "Usage is incomplete; try again.");
                var p = page;
                var rows = await Read(t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c.ComponentId!.Value),
                    SinceDate = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    Page = p,
                    PerPage = PAGE
                }, cancellationToken: t), ct);
                foreach (var u in rows.Select(r => r.Usage))
                {
                    if (u.CreatedAt == null) throw new BillingException(502, "A usage record has no date; cannot compute the day's usage.");
                    if (DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;   // the row's own (site) offset
                    var q = ParseQuantity(u.Quantity);
                    dto.Entries.Add(new UsageEntryDto { Id = u.Id ?? 0, RecordedAt = u.CreatedAt.Value, Quantity = q, Memo = u.Memo });
                    dto.TotalQuantity += q;
                }
                if (rows.Count < PAGE) break;
            }
            result.Components.Add(dto);
        }
        return result;
    }

    private static decimal ParseQuantity(Quantity1? q)
    {
        if (q != null)
        {
            if (q.TryGetInt(out var i)) return i;
            if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        }
        throw new BillingException(502, "A usage record has a quantity that cannot be read.");
    }

    // =====================================================================================
    // 10. Next billing date (staff)
    // =====================================================================================

    public async Task<SubscriptionDto> SetNextBillingDate(int id, NextBillingDateRequestBody body, CancellationToken aborted)
    {
        if (!DateOnly.TryParseExact(body.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a calendar date formatted YYYY-MM-DD.");

        using var cts = Deadline(aborted);
        var ct = cts.Token;
        var sub = (await Read(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct)).Subscription
                  ?? throw new BillingException(404, "No such subscription.");
        if (!StateIs(sub, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409, $"The next billing date can only be set on an active or trialing subscription (current state: {sub.State?.Value ?? "unknown"}).");
        if (sub.CurrentPeriodEndsAt == null) throw new BillingException(422, "The subscription has no current period to move.");

        var offset = sub.CurrentPeriodEndsAt.Value.Offset;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new BillingException(400, "The next billing date must be in the future.");
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        bool Matches(Subscription s) => s.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(s.CurrentPeriodEndsAt.Value.DateTime) == day;

        var result = await Write($"sub:{id}", null,
            t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, NoRetry, t),
            async (_, t) =>
            {
                var r = await ReadOrNull(x => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: x), t);
                return r?.Subscription != null && Matches(r.Subscription) ? r : null;
            }, ct);

        // The update response carries no next billing date: confirm by re-reading.
        var confirmed = (await Read(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct)).Subscription;
        if (confirmed == null || !Matches(confirmed))
            throw new BillingException(502, "The billing provider did not apply the new billing date.");
        return ToDto(confirmed, null);
    }

    // =====================================================================================
    // shared
    // =====================================================================================

    /// <summary>Reads the subscription and requires it to belong to the caller (404 otherwise, no existence oracle).</summary>
    private async Task<Subscription> Owned(string identity, int id, CancellationToken ct)
    {
        var sub = (await ReadOrNull(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct))?.Subscription;
        if (sub == null || !string.Equals(sub.Customer?.Reference, identity, StringComparison.Ordinal))
            throw new BillingException(404, "No such subscription.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s, bool? paid) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value ?? "unknown",
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        NextBillingAt = s.CurrentPeriodEndsAt,
        Paid = paid
    };
}
