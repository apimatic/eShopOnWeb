using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// All Maxio calls. Maxio is the system of record: nothing about subscriptions is stored locally
/// except short-lived write claims.
/// </summary>
public partial class BillingService : IBillingService
{
    private const int PageSize = 200;
    private const int MaxProductPages = 50;
    private const int MaxUsagePages = 25;
    private const int MaxInvoicePages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimExpiry = TimeSpan.FromMinutes(10);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, ILogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListResponse> ListPlansAsync(CancellationToken ct) => Run(async t =>
    {
        var (products, truncated) = await ReadPlansAsync(t);
        return new PlanListResponse(products.Select(ToPlan).ToList(), truncated);
    }, ct);

    // ------------------------------------------------------------ subscribe

    public Task<SubscriptionDto> SubscribeAsync(string caller, string planHandle, CancellationToken ct) => Run(async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();

        // The handle must be a plan this shop offers (a non-archived product), not just any product.
        await RequirePlanAsync(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase),
            $"Plan '{planHandle}' is not offered.", t);

        await using var claim = await ClaimAsync($"subscribe:{caller.ToLowerInvariant()}",
            "Another subscribe for this shopper is in progress.");

        var site = await CallB(() => _client.Sites.ReadSite(cancellationToken: t));
        var collection = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var customerId = await FindOrCreateCustomerAsync(caller, t);
        var reference = Guid.NewGuid().ToString("N");

        var created = await Settle(
            () => CallA<SubscriptionResponse, CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = collection,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null),
            async () =>
            {
                try
                {
                    return await _client.Subscriptions.FindSubscription(
                        new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: t);
                }
                catch (ApiException<FindSubscriptionError> ex) when ((int)ex.StatusCode == 404)
                {
                    return null;
                }
            });

        return await BuildAsync(created.Subscription, t);
    }, ct);

    // ----------------------------------------------------- subscription page

    public Task<SubscriptionDto> GetSubscriptionAsync(string caller, int subscriptionId, CancellationToken ct) => Run(async t =>
    {
        await RequireOwnershipAsync(caller, subscriptionId, t);
        return await BuildAsync((await ReadAsync(subscriptionId, t)).Subscription, t);
    }, ct);

    // ------------------------------------------------------- pause / resume

    public Task<SubscriptionDto> PauseAsync(string caller, int subscriptionId, CancellationToken ct) => Run(async t =>
    {
        await RequireOwnershipAsync(caller, subscriptionId, t);
        var current = (await ReadAsync(subscriptionId, t)).Subscription;
        if (current.State == SubscriptionState.OnHold) throw new BillingException(409, "The subscription is already paused.");
        if (current.State != SubscriptionState.Active && current.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription in state '{current.State}' cannot be paused.");

        var result = await Settle(
            () => CallA<SubscriptionResponse, PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(
                    new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null),
            () => ReReadIf(subscriptionId, s => s.State == SubscriptionState.OnHold, t));
        return await BuildAsync(result.Subscription, t);
    }, ct);

    public Task<SubscriptionDto> ResumeAsync(string caller, int subscriptionId, CancellationToken ct) => Run(async t =>
    {
        await RequireOwnershipAsync(caller, subscriptionId, t);
        var current = (await ReadAsync(subscriptionId, t)).Subscription;
        if (current.State != SubscriptionState.OnHold)
            throw new BillingException(409, "Only a paused subscription can be resumed.");

        var result = await Settle(
            () => CallA<SubscriptionResponse, ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(
                    new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null),
            () => ReReadIf(subscriptionId, s => s.State != SubscriptionState.OnHold, t));
        return await BuildAsync(result.Subscription, t);
    }, ct);

    // ------------------------------------------------------ cancel / restart

    public Task<SubscriptionDto> CancelAsync(string caller, int subscriptionId, CancellationToken ct) => Run(async t =>
    {
        await RequireOwnershipAsync(caller, subscriptionId, t);
        var current = (await ReadAsync(subscriptionId, t)).Subscription;
        if (current.State == SubscriptionState.Canceled) throw new BillingException(409, "The subscription is already cancelled.");

        var result = await Settle(
            () => CallA<SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(
                    new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t),
                e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? JsonSerializer.Serialize(b) : null),
            () => ReReadIf(subscriptionId, s => s.State == SubscriptionState.Canceled, t));
        return await BuildAsync(result.Subscription, t);
    }, ct);

    public Task<SubscriptionDto> RestartAsync(string caller, int subscriptionId, CancellationToken ct) => Run(async t =>
    {
        await RequireOwnershipAsync(caller, subscriptionId, t);
        var current = (await ReadAsync(subscriptionId, t)).Subscription;

        if (current.State == SubscriptionState.Canceled)
        {
            var result = await Settle(
                () => CallA<SubscriptionResponse, ReactivateSubscriptionError>(
                    () => _client.SubscriptionStatus.ReactivateSubscription(
                        new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) },
                        }, cancellationToken: t),
                    e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null),
                () => ReReadIf(subscriptionId, s => s.State != SubscriptionState.Canceled, t));
            return await BuildAsync(result.Subscription, t);
        }

        if (current.CancelAtEndOfPeriod == true || current.DelayedCancelAt is not null)
        {
            await Settle(
                () => CallA<DelayedCancellationResponse, CancelDelayedCancellationError>(
                    () => _client.SubscriptionStatus.CancelDelayedCancellation(
                        new Req.SubscriptionStatus.CancelDelayedCancellationRequest { SubscriptionId = subscriptionId }, cancellationToken: t),
                    _ => null),
                async () =>
                {
                    var s = (await ReadAsync(subscriptionId, t)).Subscription;
                    return s.CancelAtEndOfPeriod != true && s.DelayedCancelAt is null ? new DelayedCancellationResponse() : null;
                });
            return await BuildAsync((await ReadAsync(subscriptionId, t)).Subscription, t);
        }

        throw new BillingException(409, "Only a cancelled subscription can be restarted.");
    }, ct);

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(string caller, int subscriptionId, string planHandle, CancellationToken ct) => Run(async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();
        await RequireOwnershipAsync(caller, subscriptionId, t);
        var plan = await RequirePlanAsync(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase),
            $"Plan '{planHandle}' is not offered.", t);
        var current = (await ReadAsync(subscriptionId, t)).Subscription;
        if (string.Equals(current.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on that plan.");

        await Settle(
            () => CallA<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null),
            () => ReReadIf(subscriptionId,
                s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase), t));
        return await BuildAsync((await ReadAsync(subscriptionId, t)).Subscription, t);
    }, ct);

    // ----------------------------------------------------------------- usage

    public Task<UsageResponse> GetUsageAsync(string caller, int subscriptionId, DateOnly date, CancellationToken ct) => Run(async t =>
    {
        await RequireOwnershipAsync(caller, subscriptionId, t);

        var components = await CallB(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, cancellationToken: t));

        var result = new List<UsageComponentDto>();
        var truncated = false;
        // Maxio's since/until semantics are day-boundary sensitive: widen the window, then keep only the exact day.
        var since = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(date.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId is not null && x.Kind == ComponentKind.MeteredComponent))
        {
            decimal total = 0;
            var records = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) { truncated = true; break; }
                var usages = await CallB(() => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = subscriptionId,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: t));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != date) continue;
                    records++;
                    if (u.Quantity is { } q)
                    {
                        if (q.TryGetInt(out var qi)) total += qi;
                        else if (q.TryGetString(out var qs) && decimal.TryParse(qs, NumberStyles.Any, CultureInfo.InvariantCulture, out var qd)) total += qd;
                    }
                }
                if (usages.Count < PageSize) break;
            }
            result.Add(new UsageComponentDto(c!.ComponentId, c.ComponentHandle, c.Name, c.UnitName, total, records));
        }

        return new UsageResponse(subscriptionId, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }, ct);

    // ----------------------------------------------------------- admin: plans

    public Task<PlanDto> CreatePlanAsync(string name, decimal monthlyPrice, string brand, CancellationToken ct) => Run(async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");

        // The brand must be one of the shop's catalog brands.
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(t);
        var match = brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new BillingException(400, $"Unknown brand '{brand}'. Brands: {string.Join(", ", brands.Select(b => b.Brand))}.");

        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var cents = (long)Math.Round(monthlyPrice * 100m, MidpointRounding.AwayFromZero);

        await using var claim = await ClaimAsync($"plan:{handle}", "A plan with that name is being created.");

        var familyId = await FindOrCreateFamilyAsync(match.Brand, t);

        var created = await Settle(
            () => CallA<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        },
                    },
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
                conflictOn422: true),
            async () =>
            {
                try
                {
                    return await _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t);
                }
                catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
            });
        return ToPlan(created.Product);
    }, ct);

    public Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string currency, decimal price, CancellationToken ct) => Run(async t =>
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price <= 0) throw new BillingException(400, "price must be greater than zero.");
        currency = currency.Trim().ToUpperInvariant();

        var plan = await RequirePlanAsync(p => p.Id == planId, $"Plan {planId} was not found.", t, 404);

        var site = await CallB(() => _client.Sites.ReadSite(cancellationToken: t));
        var allowed = site.Site.NonPrimaryCurrencies ?? [];
        if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"Currency '{currency}' is not enabled on the billing site. Allowed: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}.");

        var pricePointId = (await CallB(() => _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t)))
            .Product.DefaultProductPricePointId
            ?? throw new BillingException(409, "The plan has no default price point to price in another currency.");

        // The SDK types the price as an int, so only whole amounts can be sent.
        if (price != decimal.Truncate(price))
            throw new BillingException(400, "Currency prices must be whole amounts.");

        await using var claim = await ClaimAsync($"currency:{planId}:{currency}", "That currency price is being set already.");

        var created = await Settle(
            () => CallA<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline }],
                    },
                }, cancellationToken: t),
                e => e.TryGetErrorArrayMapResponse1(out var b) ? JsonSerializer.Serialize(b.Errors) : null),
            async () =>
            {
                var pp = await _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: t);
                var found = pp.PricePoint.CurrencyPrices?.Where(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList();
                return found is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = found } : null;
            });

        var cp = created.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                 ?? created.CurrencyPrices.FirstOrDefault();
        return new CurrencyPriceDto(plan.Id!.Value, currency, cp?.Price is { } d ? (decimal)d : price, cp?.FormattedPrice);
    }, ct);

    // -------------------------------------------------- admin: next billing

    public Task<NextBillingDateDto> SetNextBillingDateAsync(int subscriptionId, DateOnly date, CancellationToken ct) => Run(async t =>
    {
        var current = (await ReadAsync(subscriptionId, t)).Subscription;
        if (current.State != SubscriptionState.Active)
            throw new BillingException(409, $"A subscription in state '{current.State}' is not billed on a schedule; only active subscriptions can be given a next billing date.");

        var offset = current.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
        if (target <= DateTimeOffset.UtcNow) throw new BillingException(400, "The next billing date must be in the future.");

        await Settle(
            () => CallA<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null),
            () => ReReadIf(subscriptionId, s => IsBillingOn(s, date), t));

        // The update response does not echo the date: confirm it from a re-read.
        var after = (await ReadAsync(subscriptionId, t)).Subscription;
        if (!IsBillingOn(after, date))
            throw new BillingException(502, "The billing provider accepted the change but the next billing date did not take effect.");

        string? warning = after.PaymentCollectionMethod == CollectionMethod.Automatic
            ? "The subscription is billed automatically; without a payment method on file the renewal on that date will fail and enter dunning."
            : null;
        return new NextBillingDateDto(subscriptionId, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), warning);
    }, ct);

    private static bool IsBillingOn(Subscription s, DateOnly date) =>
        s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == date;

    // ------------------------------------------------------------- internals

    private static PlanDto ToPlan(Product p) => new(
        p.Id ?? 0, p.Handle ?? string.Empty, p.Name ?? string.Empty,
        (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.ToString(), p.ProductFamily?.Name, p.Description);

    /// <summary>Non-archived products: the plans a shopper may subscribe to.</summary>
    private async Task<(List<Product> Products, bool Truncated)> ReadPlansAsync(CancellationToken t)
    {
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > MaxProductPages) return (all, true);
            var batch = await CallB(() => _client.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: t));
            all.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt is null));
            if (batch.Count < PageSize) return (all, false);
        }
    }

    private async Task<Product> RequirePlanAsync(Func<Product, bool> match, string notOffered, CancellationToken t, int status = 400)
    {
        var (plans, truncated) = await ReadPlansAsync(t);
        var found = plans.FirstOrDefault(match);
        if (found is not null) return found;
        if (truncated) throw new BillingException(503, "Cannot confirm the plan right now; the plan list is too large to read.");
        throw new BillingException(status, notOffered);
    }

    private Task<SubscriptionResponse> ReadAsync(int id, CancellationToken t) =>
        CallB(() => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t));

    private async Task<SubscriptionResponse?> ReReadIf(int id, Func<Subscription, bool> applied, CancellationToken t)
    {
        var s = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
        return applied(s.Subscription) ? s : null;
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken t)
    {
        try
        {
            var c = await _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t);
            return c.Customer.Id;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> FindOrCreateCustomerAsync(string reference, CancellationToken t)
    {
        var existing = await FindCustomerIdAsync(reference, t);
        if (existing is not null) return existing.Value;

        var at = reference.IndexOf('@');
        if (at <= 0) throw new BillingException(400, "Your account has no email address, which is needed to create a billing customer.");

        var created = await Settle(
            () => CallA<CustomerResponse, CreateCustomerError>(
                () => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = reference[..at],
                            LastName = "Shopper",
                            Email = reference,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: t),
                e => e.TryGetCustomerErrorResponse1(out var b) ? JsonSerializer.Serialize(b) : null),
            async () =>
            {
                var id = await FindCustomerIdAsync(reference, t);
                return id is null ? null : new CustomerResponse { Customer = new Customer { Id = id, Reference = reference } };
            });
        return created.Customer.Id ?? throw new BillingException(502, "Billing provider returned no customer id.");
    }

    private async Task<int> FindOrCreateFamilyAsync(string brand, CancellationToken t)
    {
        async Task<ProductFamilyResponse?> Find()
        {
            var families = await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t);
            var f = families.Select(x => x.ProductFamily)
                .FirstOrDefault(x => x is not null && x.ArchivedAt is null && string.Equals(x.Name, brand, StringComparison.OrdinalIgnoreCase));
            return f is null ? null : new ProductFamilyResponse { ProductFamily = f };
        }

        var existing = await CallB(Find);
        if (existing?.ProductFamily?.Id is { } id) return id;

        var created = await Settle(
            () => CallA<ProductFamilyResponse, CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } },
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null),
            Find);
        return created.ProductFamily?.Id ?? throw new BillingException(502, "Billing provider returned no product family id.");
    }

    /// <summary>A subscription is the caller's only if it is one of their own Maxio customer's subscriptions.</summary>
    private async Task RequireOwnershipAsync(string caller, int subscriptionId, CancellationToken t)
    {
        var customerId = await FindCustomerIdAsync(caller, t);
        if (customerId is null) throw new BillingException(404, "Subscription not found.");
        var subs = await CallB(() => _client.Customers.ListCustomerSubscriptions(
            new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: t));
        if (!subs.Any(s => s.Subscription.Id == subscriptionId))
            throw new BillingException(404, "Subscription not found.");
    }

    /// <summary>paid = nothing owed: a zero balance and no open invoice with an amount due.</summary>
    private async Task<SubscriptionDto> BuildAsync(Subscription s, CancellationToken t)
    {
        var id = s.Id ?? throw new BillingException(502, "Billing provider returned a subscription without an id.");
        var paid = (s.BalanceInCents ?? 0) == 0;
        for (var page = 1; paid; page++)
        {
            if (page > MaxInvoicePages)
                throw new BillingException(502, "Cannot determine whether the subscription is paid.");
            var invoices = await CallB(() => _client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest
            {
                SubscriptionId = id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PageSize,
            }, cancellationToken: t));
            foreach (var inv in invoices.Invoices)
            {
                if (inv.SubscriptionId != id || inv.Status != InvoiceStatus.Open) continue;
                // An amount we cannot read is not "nothing owed".
                if (!decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) || due > 0)
                {
                    paid = false;
                    break;
                }
            }
            if (invoices.Invoices.Count < PageSize) break;
        }

        return new SubscriptionDto(
            id, s.State?.ToString(), paid, s.BalanceInCents,
            new SubscribedPlanDto(s.Product?.Id, s.Product?.Handle, s.Product?.Name, s.Product?.ProductFamily?.Name),
            s.CurrentPeriodEndsAt, s.CanceledAt, s.CancelAtEndOfPeriod == true, s.DelayedCancelAt, s.AutomaticallyResumeAt,
            s.PaymentCollectionMethod?.ToString());
    }

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > 100 ? s[..100].Trim('-') : s;
    }
}
