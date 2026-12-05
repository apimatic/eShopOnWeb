using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio-facing logic of the subscription endpoints. Scoped: one instance per HTTP request.
/// Every failure that stops a request is a <see cref="BillingException"/> (status + reason).
/// </summary>
public class BillingService
{
    private const string USER_REF_PREFIX = "eshop-user:";
    private const string FAMILY_PREFIX = "eshop-brand-";
    private const int MAX_PAGES = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CustomerLocks = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<BillingService> _log;
    private CancellationToken _ct;
    private Site? _site;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, IServiceScopeFactory scopes, ILogger<BillingService> log)
    {
        _client = client;
        _brands = brands;
        _users = users;
        _scopes = scopes;
        _log = log;
    }

    // ───────────────────────── plans (#1) ─────────────────────────

    public async Task<PlanListResponse> ListPlans(CancellationToken ct)
    {
        using var cts = Begin(ct);
        var (plans, truncated) = await ListOffered();
        return new PlanListResponse(plans.Select(p => p.Dto).ToList(), truncated);
    }

    // ───────────────────────── subscribe (#2) ─────────────────────────

    public async Task<SubscriptionDto> Subscribe(string? username, string? planHandle, CancellationToken ct)
    {
        using var cts = Begin(ct);
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var plan = await RequireOffered(planHandle.Trim());
        var customer = await EnsureCustomer(username);

        // a live subscription to the same plan is not stacked a second time
        var existing = await Maxio(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: _ct));
        if (existing.Any(s => s.Subscription?.Product?.Handle == plan.Dto.Handle && IsLive(s.Subscription.State)))
            throw new BillingException(409, $"You already have a live subscription to plan '{plan.Dto.Handle}'.");

        var claimKey = $"sub:{Reference(username)}:{plan.Dto.Handle}";
        if (!await TryClaim(claimKey))
            throw new BillingException(409, "A subscription request for this plan is already in progress.");
        try
        {
            var site = await ReadSite();
            var reference = "eshop-sub-" + Guid.NewGuid().ToString("N");
            var body = new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Dto.Handle,
                        CustomerId = customer.Id,
                        // no card details are taken: bill by invoice / remittance, per the site's architecture
                        PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true
                            ? CollectionMethod.Remittance
                            : CollectionMethod.Invoice,
                        Reference = reference,
                    },
                },
            };
            var created = await Maxio(
                () => _client.Subscriptions.CreateSubscription(body, cancellationToken: _ct),
                settle: async () =>
                {
                    var found = await Maybe(() => _client.Subscriptions.FindSubscription(
                        new FindSubscriptionRequest { Reference = reference }, cancellationToken: _ct));
                    return found;
                });
            return await ToDto(created.Subscription!);
        }
        finally
        {
            await Release(claimKey);
        }
    }

    // ───────────────────────── read one (#3) ─────────────────────────

    public async Task<SubscriptionDto> GetSubscription(string? username, int id, CancellationToken ct)
    {
        using var cts = Begin(ct);
        var sub = await RequireOwned(username, id);
        return await ToDto(sub);
    }

    // ───────────────────────── pause / resume (#4) ─────────────────────────

    public async Task<SubscriptionDto> Pause(string? username, int id, CancellationToken ct)
    {
        using var cts = Begin(ct);
        var sub = await RequireOwned(username, id);
        if (sub.State == SubscriptionState.OnHold || sub.State == SubscriptionState.Paused)
            throw new BillingException(409, "The subscription is already paused.");
        var res = await Maxio(
            () => _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct),
            stateOp: true,
            settle: () => ReReadIf(id, s => s.State == SubscriptionState.OnHold));
        return await ToDto(res.Subscription!);
    }

    public async Task<SubscriptionDto> Resume(string? username, int id, CancellationToken ct)
    {
        using var cts = Begin(ct);
        var sub = await RequireOwned(username, id);
        if (sub.State != SubscriptionState.OnHold && sub.State != SubscriptionState.Paused)
            throw new BillingException(409, "The subscription is not paused.");
        var res = await Maxio(
            () => _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct),
            stateOp: true,
            settle: () => ReReadIf(id, s => s.State != SubscriptionState.OnHold && s.State != SubscriptionState.Paused));
        return await ToDto(res.Subscription!);
    }

    // ───────────────────────── cancel / restart (#5) ─────────────────────────

    public async Task<SubscriptionDto> Cancel(string? username, int id, CancellationToken ct)
    {
        using var cts = Begin(ct);
        var sub = await RequireOwned(username, id);
        if (sub.State == SubscriptionState.Canceled)
            throw new BillingException(409, "The subscription is already canceled.");
        var res = await Maxio(
            () => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct),
            stateOp: true,
            settle: () => ReReadIf(id, s => s.State == SubscriptionState.Canceled),
            settleOnRefusal: true);
        return await ToDto(res.Subscription!);
    }

    public async Task<SubscriptionDto> Restart(string? username, int id, CancellationToken ct)
    {
        using var cts = Begin(ct);
        var sub = await RequireOwned(username, id);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, "Only a canceled subscription can be restarted.");
        var res = await Maxio(
            () => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) },
                }, cancellationToken: _ct),
            stateOp: true,
            settle: () => ReReadIf(id, s => s.State != SubscriptionState.Canceled),
            settleOnRefusal: true);
        return await ToDto(res.Subscription!);
    }

    // ───────────────────────── switch plan (#6) ─────────────────────────

    public async Task<SubscriptionDto> Switch(string? username, int id, string? planHandle, CancellationToken ct)
    {
        using var cts = Begin(ct);
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var sub = await RequireOwned(username, id);
        var plan = await RequireOffered(planHandle.Trim());
        if (sub.Product?.Handle == plan.Dto.Handle)
            throw new BillingException(409, "The subscription is already on that plan.");
        var res = await Maxio(
            () => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = plan.Dto.Handle },
                    },
                }, cancellationToken: _ct),
            stateOp: true,
            settle: () => ReReadIf(id, s => s.Product?.Handle == plan.Dto.Handle),
            settleOnRefusal: true);
        return await ToDto(res.Subscription!);
    }

    // ───────────────────────── usage for a day (#7) ─────────────────────────

    public async Task<UsageDto> Usage(string? username, int id, string? date, CancellationToken ct)
    {
        using var cts = Begin(ct);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a real calendar date formatted yyyy-MM-dd.");
        await RequireOwned(username, id);

        var components = await Maxio(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: _ct));
        var metered = components
            .Select(c => c.Component)
            .Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent)
            .ToList();

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var truncated = false;
        var result = new List<UsageComponentDto>();
        foreach (var comp in metered)
        {
            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) { truncated = true; break; }
                var usages = await Maxio(() => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(comp!.ComponentId!.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = 200,
                    }, cancellationToken: _ct));
                foreach (var u in usages.Select(x => x.Usage).Where(x => x != null))
                {
                    // `until` is inclusive of the next midnight: keep only entries stamped on the asked day
                    if (u!.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) == day)
                        entries.Add(new UsageEntryDto(u.Id, at, Qty(u.Quantity), u.Memo));
                }
                if (usages.Count < 200) break;
            }
            result.Add(new UsageComponentDto(comp!.ComponentId!.Value, comp.Name, comp.UnitName,
                entries.Sum(e => e.Quantity), entries));
        }
        return new UsageDto(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "The day is the site's local calendar day.", result, truncated);
    }

    // ───────────────────────── admin: new plan (#8) ─────────────────────────

    public async Task<PlanDto> CreatePlan(CreatePlanRequest req, CancellationToken ct)
    {
        using var cts = Begin(ct);
        if (string.IsNullOrWhiteSpace(req.Name))
            throw new BillingException(400, "name is required.");
        if (req.MonthlyPrice is null || req.MonthlyPrice <= 0 || req.MonthlyPrice * 100 != Math.Round(req.MonthlyPrice.Value * 100))
            throw new BillingException(400, "monthlyPrice must be greater than zero with at most two decimals.");
        if (req.Brand is null && req.BrandId is null)
            throw new BillingException(400, "brand (a catalog brand name) is required.");

        var brands = await _brands.ListAsync(_ct);
        var brand = req.BrandId is { } bid
            ? brands.FirstOrDefault(b => b.Id == bid)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, req.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null)
            throw new BillingException(422, "The brand is not one of the brands in the shop's catalog.");

        var name = req.Name.Trim();
        var slug = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0)
            throw new BillingException(400, "name must contain letters or digits.");
        var handle = $"eshop-{brand.Id}-{slug}";
        var familyHandle = FAMILY_PREFIX + brand.Id;

        if (await Maybe(() => _client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: _ct)) is not null)
            throw new BillingException(409, $"A plan '{name}' already exists for brand '{brand.Brand}'.");

        var claimKey = $"plan:{brand.Id}:{slug}";
        if (!await TryClaim(claimKey))
            throw new BillingException(409, $"A plan '{name}' already exists for brand '{brand.Brand}'.");
        try
        {
            await EnsureFamily(brand, familyHandle);
            var created = await Maxio(
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = handle,
                            Description = $"{name} ({brand.Brand}) monthly plan",
                            PriceInCents = (long)Math.Round(req.MonthlyPrice.Value * 100),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, cancellationToken: _ct),
                settle: () => Maybe(() => _client.Products.ReadProductByHandle(
                    new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: _ct)));
            var site = await ReadSite();
            return ToPlan(created.Product, brand, site).Dto;
        }
        catch (BillingException e) when (e.StatusCode is >= 400 and < 500)
        {
            await Release(claimKey); // Maxio refused: nothing was created, the claim goes
            throw;
        }
    }

    // ───────────────────────── admin: currency price (#9) ─────────────────────────

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        using var cts = Begin(ct);
        if (string.IsNullOrWhiteSpace(req.Currency))
            throw new BillingException(400, "currency is required.");
        if (req.Price is null || req.Price <= 0)
            throw new BillingException(400, "price must be greater than zero.");
        var currency = req.Currency.Trim().ToUpperInvariant();

        var (plans, _) = await ListOffered();
        var plan = plans.FirstOrDefault(p => p.Dto.PlanId == planId)
                   ?? throw new BillingException(404, "No such plan.");

        // the currency itself is judged by Maxio: the site's own list is not trusted over its answer

        var wire = MoneyToWire(req.Price.Value);

        var points = await Maxio(() => _client.ProductPricePoints.ListProductPricePoints(
            new ListProductPricePointsRequest { ProductId = ProductIdModel.Int(planId), PerPage = 200 }, cancellationToken: _ct));
        var point = points.PricePoints.FirstOrDefault(p => p.Type == PricePointType.Default && p.ArchivedAt == null)
                    ?? throw new BillingException(422, "The plan has no default price point to price.");

        var claimKey = $"price:{planId}:{currency}";
        if (!await TryClaim(claimKey))
            throw new BillingException(409, $"The plan already has a price in {currency}.");
        try
        {
            var res = await Maxio(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = point.Id!.Value,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = wire, Role = CurrencyPriceRole.Baseline }],
                    },
                }, cancellationToken: _ct),
                settle: async () =>
                {
                    var l = await Maxio(() => _client.ProductPricePoints.ListProductPricePoints(
                        new ListProductPricePointsRequest { ProductId = ProductIdModel.Int(planId), PerPage = 200, CurrencyPrices = true }, cancellationToken: _ct));
                    var found = l.PricePoints.Where(pp => pp.Id == point.Id)
                        .SelectMany(pp => pp.CurrencyPrices ?? [])
                        .Where(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    return found.Count == 0 ? null : new CurrencyPricesResponse { CurrencyPrices = found };
                });
            var cp = res.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto(planId, currency, cp?.FormattedPrice, cp?.Price);
        }
        catch (BillingException e) when (e.StatusCode is >= 400 and < 500)
        {
            await Release(claimKey);
            throw;
        }
    }

    // ───────────────────────── admin: next billing date (#10) ─────────────────────────

    public async Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly? date, CancellationToken ct)
    {
        using var cts = Begin(ct);
        if (date is null)
            throw new BillingException(400, "date is required (yyyy-MM-dd).");
        var sub = await Maybe(() => _client.Subscriptions.ReadSubscription(
                      new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct))
                  ?? throw new BillingException(404, "No such subscription.");
        var s = sub.Subscription!;
        if (date.Value <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "date must be in the future.");
        if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing && s.State != SubscriptionState.PastDue)
            throw new BillingException(409, $"A subscription in state '{s.State}' is not billed, so it has no billing date to set.");

        var offset = s.CurrentPeriodEndsAt?.Offset ?? s.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(date.Value.ToDateTime(new TimeOnly(12, 0)), offset);
        var res = await Maxio(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: _ct),
            stateOp: true,
            settle: () => ReReadIf(id, x => x.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == date.Value),
            settleOnRefusal: true);
        // the update answer does not carry the new date: read it back
        var fresh = await Maxio(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct));
        return await ToDto(fresh.Subscription ?? res.Subscription!);
    }

    // ═════════════════════════ helpers ═════════════════════════

    private CancellationTokenSource Begin(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        _ct = cts.Token;
        return cts;
    }

    private static bool IsLive(SubscriptionState? s) =>
        s != SubscriptionState.Canceled && s != SubscriptionState.Expired && s != SubscriptionState.FailedToCreate;

    private static string Reference(string? username) => USER_REF_PREFIX + (username ?? string.Empty).Trim().ToLowerInvariant();

    private static decimal Qty(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return q.TryGetInt(out var i) ? i : 0;
    }

    // The wire unit of CreateProductCurrencyPrice.Price (an int): whole currency units; a fractional price is refused.
    private static int MoneyToWire(decimal price)
    {
        if (price != Math.Round(price) || price > int.MaxValue)
            throw new BillingException(422, "Currency prices must be whole amounts of the currency.");
        return (int)price;
    }

    private async Task<Site> ReadSite() =>
        _site ??= (await Maxio(() => _client.Sites.ReadSite(cancellationToken: _ct))).Site
                  ?? throw new BillingException(502, "The billing site could not be read.");

    // ── plans ──

    private record Offered(PlanDto Dto);

    private Offered ToPlan(Product p, CatalogBrand brand, Site site) =>
        new(new PlanDto(p.Id!.Value, p.Handle ?? string.Empty, p.Name ?? string.Empty,
            (p.PriceInCents ?? 0) / 100m, site.Currency, brand.Brand, brand.Id));

    private async Task<(List<Offered> Plans, bool Truncated)> ListOffered()
    {
        var brands = await _brands.ListAsync(_ct);
        var site = await ReadSite();
        var plans = new List<Offered>();
        var truncated = false;
        foreach (var brand in brands)
        {
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) { truncated = true; break; }
                List<ProductResponse> products;
                try
                {
                    products = (await Maxio(() => _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = "handle:" + FAMILY_PREFIX + brand.Id,
                            Page = page,
                            PerPage = 200,
                        }, cancellationToken: _ct))).ToList();
                }
                catch (BillingException e) when (e.StatusCode == 404)
                {
                    break; // no family for this brand yet: no plans
                }
                foreach (var pr in products)
                {
                    var p = pr.Product;
                    if (p?.Id != null && p.ArchivedAt == null && p.Interval == 1 && p.IntervalUnit == IntervalUnit.Month)
                        plans.Add(ToPlan(p, brand, site));
                }
                if (products.Count < 200) break;
            }
        }
        return (plans, truncated);
    }

    private async Task<Offered> RequireOffered(string handle)
    {
        var (plans, _) = await ListOffered();
        return plans.FirstOrDefault(p => string.Equals(p.Dto.Handle, handle, StringComparison.OrdinalIgnoreCase))
               ?? throw new BillingException(404, $"Plan '{handle}' is not one of the plans on offer.");
    }

    private async Task EnsureFamily(CatalogBrand brand, string familyHandle)
    {
        var exists = true;
        try
        {
            await Maxio(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + familyHandle, PerPage = 1 }, cancellationToken: _ct));
        }
        catch (BillingException e) when (e.StatusCode == 404) { exists = false; }
        if (exists) return;
        try
        {
            await Maxio(() => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle },
                },
            }, cancellationToken: _ct));
        }
        catch (BillingException e) when (e.StatusCode is 409 or 422)
        {
            // the family appeared meanwhile (handle taken): carry on with it
        }
    }

    // ── account link ──

    private async Task<Customer?> FindCustomer(string? username)
    {
        var res = await Maybe(() => _client.Customers.ReadCustomerByReference(
            new ReadCustomerByReferenceRequest { Reference = Reference(username) }, cancellationToken: _ct));
        return res?.Customer;
    }

    /// <summary>Found by the reference first; created (from what the app holds) only when the lookup is empty.</summary>
    private async Task<Customer> EnsureCustomer(string? username)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new BillingException(401, "The token carries no user name.");
        var found = await FindCustomer(username);
        if (found?.Id != null) return found;

        var gate = CustomerLocks.GetOrAdd(Reference(username), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(_ct);
        try
        {
            found = await FindCustomer(username);
            if (found?.Id != null) return found;

            var user = await _users.FindByNameAsync(username);
            if (string.IsNullOrWhiteSpace(user?.Email))
                throw new BillingException(422, "Your account has no email address, which billing needs.");
            var email = user!.Email!;
            var local = email.Split('@')[0];
            try
            {
                var created = await Maxio(
                    () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(local) ? username : local,
                                LastName = "(eShopOnWeb)",
                                Email = email,
                                Reference = Reference(username),
                                Organization = username,
                            },
                        },
                    }, cancellationToken: _ct),
                    settle: async () => (await FindCustomer(username)) is { } c ? new CustomerResponse { Customer = c } : null);
                return created.Customer ?? throw new BillingException(502, "Maxio returned no customer.");
            }
            catch (BillingException e) when (e.StatusCode is 409 or 422)
            {
                // two first requests at once: the reference is taken. Take the record the other one made.
                var again = await FindCustomer(username);
                if (again?.Id != null) return again;
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Subscription> RequireOwned(string? username, int id)
    {
        const string NOT_FOUND = "No such subscription.";
        if (string.IsNullOrWhiteSpace(username))
            throw new BillingException(401, "The token carries no user name.");
        var customer = await FindCustomer(username);
        if (customer?.Id == null) throw new BillingException(404, NOT_FOUND);
        var res = await Maybe(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct));
        var sub = res?.Subscription;
        if (sub?.Customer?.Id != customer.Id) throw new BillingException(404, NOT_FOUND);
        return sub;
    }

    // ── subscription → DTO (paid) ──

    private async Task<SubscriptionDto> ToDto(Subscription s)
    {
        var owes = (s.BalanceInCents ?? 0) > 0;
        var partial = false;
        var site = await ReadSite();
        if (!owes && site.RelationshipInvoicingEnabled == true)
        {
            for (var page = 1; ; page++)
            {
                if (page > 20) { partial = true; break; }
                var inv = await Maxio(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = s.Id,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = 100,
                }, cancellationToken: _ct));
                foreach (var i in inv.Invoices)
                    if (decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                        owes = true;
                if (owes || inv.Invoices.Count < 100) break;
            }
        }
        // more invoices than the cap could still carry a due amount: not provably paid
        var paid = !owes && !partial;
        return new SubscriptionDto(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.State?.Value, paid, partial,
            s.BalanceInCents, s.CurrentPeriodEndsAt ?? s.NextAssessmentAt, s.CanceledAt);
    }

    // ── claims (the app's own store; the primary key refuses the second claim) ──

    private async Task<bool> TryClaim(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.MaxioClaims.Add(new MaxioClaim { Key = key, CreatedUtc = DateTime.UtcNow });
        try
        {
            await db.SaveChangesAsync(_ct);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return false;
        }
    }

    private async Task Release(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.MaxioClaims.FindAsync(new object[] { key }, CancellationToken.None);
        if (row != null)
        {
            db.MaxioClaims.Remove(row);
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    // ── Maxio call wrapper: one ladder for every call ──

    private async Task<Subscription?> ReReadIf(int id, Func<Subscription, bool> done)
    {
        var res = await Maybe(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct));
        return res?.Subscription is { } s && done(s) ? s : null;
    }

    private async Task<T?> Maybe<T>(Func<Task<T>> call) where T : class
    {
        try { return await Maxio(call); }
        catch (BillingException e) when (e.StatusCode == 404) { return null; }
    }

    // settle overloads: a re-read that returns the result when the write took effect, else null
    private Task<SubscriptionResponse> Maxio(Func<Task<SubscriptionResponse>> call, bool stateOp, Func<Task<Subscription?>> settle, bool settleOnRefusal = false) =>
        Maxio(call, stateOp, async () => (await settle()) is { } s ? new SubscriptionResponse { Subscription = s } : null, settleOnRefusal);

    private Task<SubscriptionResponse> Maxio(Func<Task<SubscriptionResponse>> call, Func<Task<SubscriptionResponse?>> settle) =>
        Maxio(call, false, settle);

    private async Task<T> Maxio<T>(Func<Task<T>> call, bool stateOp = false, Func<Task<T?>>? settle = null, bool settleOnRefusal = false) where T : class
    {
        try
        {
            return await call();
        }
        catch (BillingException) { throw; }
        catch (ApiException ex) when (settle != null && settleOnRefusal && (int)ex.StatusCode == 422)
        {
            // a resend by the SDK of an applied PUT/DELETE is refused: settle from what Maxio holds
            var r = await settle();
            if (r != null) return r;
            throw Translate(ex, stateOp);
        }
        catch (ApiException ex) { throw Translate(ex, stateOp); }
        catch (SdkConnectionException ex) // includes SdkTimeoutException: the write may still have landed
        {
            _log.LogWarning(ex, "Maxio call failed without a usable answer");
            if (settle != null)
            {
                try
                {
                    var r = await settle();
                    if (r != null) return r;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _log.LogWarning(e, "Re-reading Maxio after an unknown outcome failed too");
                }
                throw new BillingException(504, "The billing system did not answer and the outcome is unknown. Check the subscription before retrying.", ex);
            }
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or were not applied");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
    }

    private BillingException Translate(ApiException ex, bool stateOp)
    {
        var status = (int)ex.StatusCode;
        var reason = Reason(ex);
        _log.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Reason}", status, ex.Method, ex.RequestUri?.AbsolutePath, reason);
        if (ex is ResponseDeserializationException)
            return status is >= 200 and < 300
                ? new BillingException(502, "The billing system answered with something unreadable; the outcome is unknown.", ex)
                : new BillingException(status is >= 400 and < 500 && status is not (401 or 403 or 429) ? status : 502, reason, ex);
        return status switch
        {
            404 => new BillingException(404, reason, ex),
            422 => new BillingException(stateOp ? 409 : 422, reason, ex),
            400 or 409 => new BillingException(status == 400 ? 422 : 409, reason, ex),
            401 or 403 => new BillingException(502, "The billing system is unavailable.", ex),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", ex),
            _ => new BillingException(502, "The billing system failed to carry out the request.", ex),
        };
    }

    private static IEnumerable<string> FlattenError(string key, System.Text.Json.JsonElement v) =>
        v.ValueKind == System.Text.Json.JsonValueKind.Array
            ? v.EnumerateArray().Select(x => $"{key}: {x.ToString()}")
            : new[] { $"{key}: {v}" };

    private static string Join(IEnumerable<string>? l) => l is null ? string.Empty : string.Join("; ", l);

    private static string Reason(ApiException ex)
    {
        string? r = ex switch
        {
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var u)
                ? (u.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : u.TryGetSingleErrorResponse1(out var one) ? one.Error : null)
                : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) && m.Errors != null
                ? string.Join("; ", m.Errors.SelectMany(kv => FlattenError(kv.Key, kv.Value)).Distinct())
                : null,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(r) ? $"The billing system refused the request (HTTP {(int)ex.StatusCode})." : r;
    }
}
