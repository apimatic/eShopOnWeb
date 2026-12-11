using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Subscription billing on top of Maxio (system of record). Every method throws <see cref="BillingException"/> for a refusal.</summary>
public class BillingService
{
    private const string CustomerPrefix = "eshop-user:";
    private const string FamilyPrefix = "eshop-brand-";
    private const int MaxFamilyPages = 10;
    private const int MaxUsagePages = 25;
    private const int MaxInvoicePages = 5;

    private readonly MaxioGateway _gw;
    private readonly Converge _converge;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;
    private Site? _site;

    public BillingService(MaxioGateway gw, Converge converge, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _gw = gw;
        _converge = converge;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    public static string CustomerKey(string userName) => CustomerPrefix + userName.Trim().ToLowerInvariant();

    private static string? S(Subscription s) => s.State?.Value;
    private static bool Is(Subscription s, params string[] states) => S(s) is { } v && states.Contains(v);

    // ---------- site / customer ----------

    private async Task<Site> GetSite(CancellationToken ct)
    {
        if (_site != null) return _site;
        var r = await _gw.Read((c, t) => c.Sites.ReadSite(cancellationToken: t), ct);
        return _site = r.Site;
    }

    public async Task<Customer> EnsureCustomer(string userName, CancellationToken ct)
    {
        var key = CustomerKey(userName);
        var response = await _converge.Once(key,
            find: t => _gw.ReadOrNull((c, x) => c.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = key }, cancellationToken: x), t),
            write: async t =>
            {
                var user = await _users.FindByNameAsync(userName);
                if (string.IsNullOrWhiteSpace(user?.Email))
                    throw new BillingException(422, "Your account has no email address, so it cannot be billed.");
                var email = user!.Email!;
                return await _gw.Write((c, x) => c.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = email.Split('@')[0],
                            LastName = "Shopper",
                            Email = email,
                            Reference = key,
                        },
                    },
                }, cancellationToken: x));
            },
            ct);
        return response.Customer;
    }

    // ---------- plans ----------

    public sealed record OfferedPlan(Product Product, int BrandId, string BrandName);

    private static int? BrandIdOfFamily(string? handle)
        => handle != null && handle.StartsWith(FamilyPrefix, StringComparison.Ordinal) &&
           int.TryParse(handle.AsSpan(FamilyPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static decimal ToUnits(long? cents) => (cents ?? 0) / 100m;

    public PlanDto ToDto(OfferedPlan p, string? currency) => new()
    {
        Id = p.Product.Id ?? 0,
        Handle = p.Product.Handle,
        Name = p.Product.Name,
        MonthlyPrice = ToUnits(p.Product.PriceInCents),
        Currency = currency,
        BrandId = p.BrandId,
        BrandName = p.BrandName,
    };

    public async Task<string?> PrimaryCurrency(CancellationToken ct) => (await GetSite(ct)).Currency;

    /// <summary>Plans this app offers: non-archived products of the per-brand families of existing catalog brands.</summary>
    public async Task<PlanListDto> ListPlans(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);
        var families = await _gw.Read((c, t) => c.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
        var currency = (await GetSite(ct)).Currency;
        var result = new PlanListDto();
        foreach (var fam in families.Select(f => f.ProductFamily).Where(f => f is { ArchivedAt: null }))
        {
            if (BrandIdOfFamily(fam!.Handle) is not { } brandId || !brands.TryGetValue(brandId, out var brandName)) continue;
            for (var page = 1; ; page++)
            {
                if (page > MaxFamilyPages) { result.Truncated = true; break; }
                var pageNo = page;
                var items = await _gw.Read((c, t) => c.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = fam.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Page = pageNo,
                    PerPage = 200,
                }, cancellationToken: t), ct);
                foreach (var p in items.Select(i => i.Product).Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle)))
                    result.Plans.Add(ToDto(new OfferedPlan(p, brandId, brandName), currency));
                if (items.Count < 200) break;
            }
        }
        return result;
    }

    private async Task<OfferedPlan> RequireOffered(Product? p, string what, CancellationToken ct)
    {
        if (p is null || p.ArchivedAt != null || BrandIdOfFamily(p.ProductFamily?.Handle) is not { } brandId)
            throw new BillingException(404, $"Unknown plan {what}.");
        var brand = (await _brands.ListAsync(ct)).FirstOrDefault(b => b.Id == brandId);
        if (brand == null) throw new BillingException(404, $"Unknown plan {what}.");
        return new OfferedPlan(p, brandId, brand.Brand);
    }

    public async Task<OfferedPlan> FindOfferedPlan(string handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var h = handle.Trim();
        var r = await _gw.Read((c, t) => c.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = h }, cancellationToken: t),
            ct, notFound: $"Unknown plan '{h}'.");
        return await RequireOffered(r.Product, $"'{h}'", ct);
    }

    public async Task<OfferedPlan> FindOfferedPlanById(int planId, CancellationToken ct)
    {
        var r = await _gw.Read((c, t) => c.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t),
            ct, notFound: $"Unknown plan {planId}.");
        return await RequireOffered(r.Product, planId.ToString(CultureInfo.InvariantCulture), ct);
    }

    // ---------- subscriptions ----------

    private static Subscription Sub(SubscriptionResponse? r)
        => r?.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.", true);

    public async Task<Subscription> LoadOwned(int subscriptionId, string userName, CancellationToken ct)
    {
        var r = await _gw.Read((c, t) => c.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t),
            ct, notFound: "Subscription not found.");
        var sub = Sub(r);
        if (!string.Equals(sub.Customer?.Reference, CustomerKey(userName), StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    public async Task<Subscription> Subscribe(string userName, string planHandle, CancellationToken ct)
    {
        var plan = await FindOfferedPlan(planHandle, ct);
        var customer = await EnsureCustomer(userName, ct);
        var site = await GetSite(ct);
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var custRef = customer.Reference ?? CustomerKey(userName);
        var key = $"eshop-sub:{custRef}:{plan.Product.Handle}";
        var sub = await _converge.Once(key,
            find: async t =>
            {
                var r = await _gw.ReadOrNull((c, x) => c.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = key }, cancellationToken: x), t);
                return r?.Subscription is { } s && s.Reference == key ? s : null;
            },
            write: async t => Sub(await _gw.Write((c, x) => c.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Product.Handle,
                        CustomerReference = custRef,
                        PaymentCollectionMethod = method,
                        Reference = key,
                    },
                },
            }, cancellationToken: x), ex => ex is ApiException<CreateSubscriptionError> a && a.Error.TryGetErrorListResponse1(out var b) ? MaxioGateway.Join(b) : null)),
            ct);
        if (Is(sub, "canceled", "expired"))
            throw new BillingException(409, "You already have a cancelled subscription to this plan; restart it instead.");
        return sub;
    }

    public async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        var paid = await IsPaid(s, ct);
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = S(s),
            Paid = paid,
            BalanceDue = Math.Max(0, ToUnits(s.BalanceInCents)),
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PlanId = s.Product?.Id,
            NextBillingDate = s.NextAssessmentAt,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
        };
    }

    private async Task<bool> IsPaid(Subscription s, CancellationToken ct)
    {
        if ((s.BalanceInCents ?? 0) > 0) return false;
        if ((await GetSite(ct)).RelationshipInvoicingEnabled != true) return true;
        for (var page = 1; page <= MaxInvoicePages; page++)
        {
            var pageNo = page;
            var r = await _gw.Read((c, t) => c.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = s.Id,
                Status = InvoiceStatus.Open,
                Page = pageNo,
                PerPage = 200,
            }, cancellationToken: t), ct);
            if (r.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) && d > 0)) return false;
            if (r.Invoices.Count < 200) return true;
        }
        throw new BillingException(502, "Could not determine whether the subscription is paid.");
    }

    /// <summary>Load, short-circuit when the target state already holds, refuse when not allowed, write, settle an unknown outcome by re-reading.</summary>
    private async Task<Subscription> Transition(int id, string userName, string[] alreadyStates, string[] allowedFrom,
        string notAllowedReason, Func<Task<Subscription>> write, string[] doneStates, CancellationToken ct)
    {
        var sub = await LoadOwned(id, userName, ct);
        if (Is(sub, alreadyStates)) return sub;
        if (!Is(sub, allowedFrom)) throw new BillingException(409, notAllowedReason);
        try
        {
            return await write();
        }
        catch (BillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
        {
            var again = await LoadOwned(id, userName, CancellationToken.None);
            if (Is(again, doneStates)) return again;
            throw;
        }
    }

    public Task<Subscription> Pause(int id, string user, CancellationToken ct) => Transition(id, user,
        new[] { "on_hold" }, new[] { "active", "trialing" }, "Only an active subscription can be paused.",
        async () => Sub(await _gw.Write((c, x) => c.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
            ex => ex is ApiException<PauseSubscriptionError> a && a.Error.TryGetErrorListResponse1(out var b) ? MaxioGateway.Join(b) : null)),
        new[] { "on_hold" }, ct);

    public Task<Subscription> Resume(int id, string user, CancellationToken ct) => Transition(id, user,
        new[] { "active", "trialing" }, new[] { "on_hold" },
        "Only a paused subscription can be resumed (a cancelled one must be restarted).",
        async () => Sub(await _gw.Write((c, x) => c.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
            ex => ex is ApiException<ResumeSubscriptionError> a && a.Error.TryGetErrorListResponse1(out var b) ? MaxioGateway.Join(b) : null)),
        new[] { "active", "trialing" }, ct);

    private static readonly string[] AllStates =
    {
        "pending", "failed_to_create", "trialing", "assessing", "active", "soft_failure", "past_due", "suspended",
        "canceled", "expired", "paused", "unpaid", "trial_ended", "on_hold", "awaiting_signup",
    };

    public Task<Subscription> Cancel(int id, string user, CancellationToken ct) => Transition(id, user,
        new[] { "canceled" }, AllStates.Where(x => x != "expired" && x != "canceled").ToArray(), "An expired subscription cannot be cancelled.",
        async () => Sub(await _gw.Write((c, x) => c.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: x))),
        new[] { "canceled" }, ct);

    public Task<Subscription> Restart(int id, string user, CancellationToken ct) => Transition(id, user,
        new[] { "active", "trialing" }, new[] { "canceled" }, "Only a cancelled subscription can be restarted.",
        async () => Sub(await _gw.Write((c, x) => c.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) },
        }, cancellationToken: x), ex => ex is ApiException<ReactivateSubscriptionError> a && a.Error.TryGetErrorListResponse1(out var b) ? MaxioGateway.Join(b) : null)),
        new[] { "active", "trialing" }, ct);

    public async Task<Subscription> Switch(int id, string user, string planHandle, CancellationToken ct)
    {
        var target = await FindOfferedPlan(planHandle, ct);
        var sub = await LoadOwned(id, user, ct);
        if (Is(sub, "expired", "failed_to_create", "pending"))
            throw new BillingException(409, "This subscription cannot be switched in its current state.");
        if (sub.Product?.Handle == target.Product.Handle) return sub;
        try
        {
            if (Is(sub, "active", "trialing"))
                return Sub(await _gw.Write((c, x) => c.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = target.Product.Handle, PreservePeriod = true },
                    },
                }, cancellationToken: x), ex => ex is ApiException<MigrateSubscriptionProductError> a && a.Error.TryGetErrorListResponse1(out var b) ? MaxioGateway.Join(b) : null));
            return Sub(await _gw.Write((c, x) => c.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest
                {
                    Subscription = new UpdateSubscription { ProductHandle = target.Product.Handle, DeferSignup = null },
                },
            }, cancellationToken: x), ex => ex is ApiException<UpdateSubscriptionError> a && a.Error.TryGetErrorListResponse1(out var b) ? MaxioGateway.Join(b) : null));
        }
        catch (BillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
        {
            var again = await LoadOwned(id, user, CancellationToken.None);
            if (again.Product?.Handle == target.Product.Handle) return again;
            throw;
        }
    }

    // ---------- usage ----------

    public async Task<UsageDto> UsageForDay(int id, string user, DateOnly day, CancellationToken ct)
    {
        await LoadOwned(id, user, ct);
        var comps = await _gw.Read((c, t) => c.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);
        var dto = new UsageDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var since = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero);
        var until = since.AddDays(1);
        foreach (var comp in comps.Select(c => c.Component).Where(c => c is { ArchivedAt: null } && c.Kind == ComponentKind.MeteredComponent))
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) { dto.Truncated = true; break; }
                var pageNo = page;
                var usages = await _gw.Read((c, t) => c.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = pageNo,
                    PerPage = 200,
                }, cancellationToken: t), ct);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u.CreatedAt is not { } at || DateOnly.FromDateTime(at.DateTime) != day) continue;
                    decimal qty = 0;
                    if (u.Quantity is { } q)
                    {
                        if (q.TryGetInt(out var qi)) qty = qi;
                        else if (q.TryGetString(out var qs) && decimal.TryParse(qs, NumberStyles.Any, CultureInfo.InvariantCulture, out var qd)) qty = qd;
                    }
                    var name = comp!.Name ?? comp.ComponentHandle ?? "component";
                    dto.Entries.Add(new UsageEntryDto { Component = name, ComponentId = comp.ComponentId, Unit = comp.UnitName, Quantity = qty, Memo = u.Memo, RecordedAt = at });
                    dto.TotalsByComponent[name] = dto.TotalsByComponent.GetValueOrDefault(name) + qty;
                }
                if (usages.Count < 200) break;
            }
        }
        return dto;
    }

    // ---------- staff ----------

    public static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > 60 ? s[..60].Trim('-') : s;
    }

    public async Task<OfferedPlan> CreatePlan(string? name, decimal monthlyPrice, int brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (monthlyPrice < 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice) throw new BillingException(400, "The monthly price must be zero or more with at most 2 decimals.");
        var slug = Slug(name);
        if (slug.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");
        var brand = (await _brands.ListAsync(ct)).FirstOrDefault(b => b.Id == brandId)
            ?? throw new BillingException(400, $"Brand {brandId} is not a brand in the catalog.");
        var cents = (long)decimal.Round(monthlyPrice * 100, 0);
        var famHandle = FamilyPrefix + brandId.ToString(CultureInfo.InvariantCulture);
        var handle = $"eshop-plan-{brandId}-{slug}";
        var trimmed = name.Trim();

        var family = await _converge.Once("family:" + famHandle,
            find: async t => (await _gw.Read((c, x) => c.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: x), t))
                .Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == famHandle),
            write: async t => (await _gw.Write((c, x) => c.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand ?? famHandle, Handle = famHandle } },
            }, cancellationToken: x), ex => ex is ApiException<CreateProductFamilyError> a && a.Error.TryGetErrorListResponse1(out var b) ? MaxioGateway.Join(b) : null)).ProductFamily
                ?? throw new BillingException(502, "Billing provider returned no product family.", true),
            ct);

        var response = await _converge.Once("plan:" + handle,
            find: async t => await _gw.ReadOrNull((c, x) => c.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: x), t),
            write: t => _gw.Write((c, x) => c.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = trimmed,
                        Description = trimmed,
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle,
                    },
                },
            }, cancellationToken: x), ex => ex is ApiException<CreateProductError> a && a.Error.TryGetErrorListResponse1(out var b) ? MaxioGateway.Join(b) : null),
            ct);
        var p = response.Product;
        if (p.Name != trimmed || p.PriceInCents != cents)
            throw new BillingException(409, "A plan with this name already exists for this brand with a different price.");
        return new OfferedPlan(p, brandId, brand.Brand);
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "A currency is required.");
        if (price < 0) throw new BillingException(400, "The price must be zero or more.");
        var cur = currency.Trim().ToUpperInvariant();
        var plan = await FindOfferedPlanById(planId, ct);
        var site = await GetSite(ct);
        if (string.Equals(site.Currency, cur, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{cur} is the primary currency; change the plan's monthly price instead.");
        if (site.NonPrimaryCurrencies?.Contains(cur, StringComparer.OrdinalIgnoreCase) != true)
            throw new BillingException(422, $"{cur} is not a currency enabled on the billing site.");
        var pricePointId = plan.Product.DefaultProductPricePointId
            ?? throw new BillingException(422, "The plan has no default price point.");

        async Task<CurrencyPrice?> Existing(CancellationToken t)
        {
            var pp = await _gw.Read((c, x) => c.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: x), t);
            return pp.PricePoint.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, cur, StringComparison.OrdinalIgnoreCase));
        }

        var asDouble = (double)price;
        bool Same(CurrencyPrice? p) => p != null && Math.Abs((p.Price ?? double.NaN) - asDouble) < 0.0001;
        var found = await Existing(ct);
        if (Same(found)) return new CurrencyPriceDto { PlanId = planId, Currency = cur, Price = found!.Price!.Value };

        try
        {
            if (found == null)
            {
                await _gw.Write((c, x) => c.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = cur, Price = (int)Math.Round(price, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline } },
                    },
                }, cancellationToken: x));
                found = await Existing(CancellationToken.None);
            }
            if (!Same(found) && found?.Id is { } priceId)
            {
                await _gw.Write((c, x) => c.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = priceId, Price = asDouble } } },
                }, cancellationToken: x));
            }
        }
        catch (BillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
        {
            if (!Same(await Existing(CancellationToken.None))) throw;
        }
        var final = await Existing(CancellationToken.None);
        if (!Same(final))
            throw new BillingException(422, "The billing provider did not accept that currency price for this plan.");
        return new CurrencyPriceDto { PlanId = planId, Currency = cur, Price = final!.Price!.Value };
    }

    public async Task<Subscription> SetNextBillingDate(int subscriptionId, DateOnly date, CancellationToken ct)
    {
        var r = await _gw.Read((c, t) => c.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t),
            ct, notFound: "Subscription not found.");
        var sub = Sub(r);
        if (sub.Customer?.Reference?.StartsWith(CustomerPrefix, StringComparison.Ordinal) != true)
            throw new BillingException(404, "Subscription not found.");
        if (!Is(sub, "active", "trialing"))
            throw new BillingException(409, "Only an active subscription has a next billing date that can be set.");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new BillingException(409, "This subscription is billed on a calendar day (snap day); its billing date cannot be set directly.");
        var anchor = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt
            ?? throw new BillingException(409, "This subscription has no upcoming billing date.");
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(anchor.Offset).DateTime);
        if (date <= today) throw new BillingException(400, "The date must be in the future.");
        bool Done(Subscription s) =>
            s.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.DateTime) == date &&
            (s.CurrentPeriodEndsAt is not { } e || DateOnly.FromDateTime(e.DateTime) == date);
        if (Done(sub)) return sub;
        var at = new DateTimeOffset(date.Year, date.Month, date.Day, 12, 0, 0, anchor.Offset);
        try
        {
            await _gw.Write((c, x) => c.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at, DeferSignup = null } },
            }, cancellationToken: x), ex => ex is ApiException<UpdateSubscriptionError> a && a.Error.TryGetErrorListResponse1(out var b) ? MaxioGateway.Join(b) : null);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            _logger.LogWarning("Next billing date write outcome unknown for {Id}; re-reading", subscriptionId);
        }
        var after = Sub(await _gw.Read((c, t) => c.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t),
            CancellationToken.None, notFound: "Subscription not found."));
        if (!Done(after)) throw new BillingException(422, "The billing provider did not move the next billing date to that day.");
        return after;
    }
}
