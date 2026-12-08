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
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place that talks to Maxio. Every public method runs under one total deadline,
/// translates Maxio failures into <see cref="BillingException"/> (a 4xx/5xx plus reason) and
/// keeps writes from being resent by the SDK.
/// </summary>
public sealed class BillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private const int PerPage = 200;
    // Maxio's product listing is slow per row, so plans are read in small pages
    private const int PlanPerPage = 50;
    private const int MaxPlanPages = 100;
    private const int MaxOtherPages = 25;

    // Writes are never resent by the SDK; reads keep the client's retries.
    private static readonly RequestOptions WriteOptions = new()
    {
        MaxRetries = 0,
        Timeout = MaxioServiceCollectionExtensions.AttemptTimeout,
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> log)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _log = log;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListDto> ListPlans(CancellationToken ct) =>
        Guard(ct, async t => await LoadPlans(t));

    private async Task<PlanListDto> LoadPlans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PlanPerPage }, cancellationToken: ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p?.Id == null || string.IsNullOrEmpty(p.Handle) || p.ArchivedAt != null) continue;
                plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, (p.PriceInCents ?? 0) / 100m,
                    p.Interval ?? 1, p.IntervalUnit?.Value, p.ProductFamily?.Name));
            }
            if (batch.Count < PlanPerPage) return new PlanListDto(plans, false, null);
        }
        return new PlanListDto(plans, true, MaxPlanPages + 1);
    }

    /// <summary>A plan is offered when it is a non-archived Maxio product (the same set <see cref="ListPlans"/> returns).</summary>
    private async Task<PlanDto> RequireOffered(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var p = await TryReadProduct(handle.Trim(), ct);
        if (p?.Id == null || string.IsNullOrEmpty(p.Handle) || p.ArchivedAt != null)
            throw new BillingException(404, $"There is no plan with handle '{handle}'.");
        return new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, (p.PriceInCents ?? 0) / 100m,
            p.Interval ?? 1, p.IntervalUnit?.Value, p.ProductFamily?.Name);
    }

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct) =>
        Guard(ct, async t =>
        {
            var plan = await RequireOffered(planHandle, t);
            var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
            var customerId = await EnsureCustomer(user, t);

            var existing = await ListCustomerSubscriptions(customerId, t);
            if (existing.Any(s => s.Product?.Handle?.Equals(plan.Handle, StringComparison.OrdinalIgnoreCase) == true &&
                                  IsLive(s)))
                throw new BillingException(409, $"You already have a live subscription to plan '{plan.Handle}'.");

            var key = $"subscribe:{UserKey(user)}:{plan.Handle.ToLowerInvariant()}";
            var reference = Guid.NewGuid().ToString();
            var unknown = false;
            await TakeClaim(key, "A subscribe to this plan is already in progress.");
            try
            {
                var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
                var body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                        Reference = reference,
                    },
                };
                try
                {
                    var created = await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>(
                        () => _client.Subscriptions.CreateSubscription(
                            new CreateSubscriptionOperationRequest { Body = body }, WriteOptions, t),
                        e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null);
                    _log.LogInformation("subscribe user={User} plan={Plan} sub={Sub}", user, plan.Handle, created.Subscription?.Id);
                    return ToDto(created.Subscription!, null);
                }
                catch (Exception ex) when (IsUnknownOutcome(ex))
                {
                    var found = await Reconcile(async () =>
                    {
                        try
                        {
                            var r = await _client.Subscriptions.FindSubscription(
                                new FindSubscriptionRequest { Reference = reference }, cancellationToken: t);
                            var s = r.Subscription;
                            return s != null && s.Customer?.Id == customerId &&
                                   string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) ? s : null;
                        }
                        catch (ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>) { return null; }
                    });
                    if (found == null) { unknown = true; throw Unknown("subscribe", ex); }
                    return ToDto(found, null);
                }
            }
            finally
            {
                if (!unknown) await ReleaseClaim(key);
            }
        });

    // ---------------------------------------------------------------- read

    public Task<SubscriptionDto> GetSubscription(string user, int id, CancellationToken ct) =>
        Guard(ct, async t =>
        {
            var sub = await Owned(id, user, t);
            return ToDto(sub, await IsPaid(sub, t));
        });

    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if ((sub.BalanceInCents ?? 0) > 0) return false;
        var state = sub.State?.Value;
        if (state is "past_due" or "unpaid" or "soft_failure") return false;
        for (var page = 1; page <= MaxOtherPages; page++)
        {
            var resp = await _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);
            var invoices = resp.Invoices ?? new List<Invoice>();
            foreach (var inv in invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (invoices.Count < PerPage) return true;
        }
        throw new BillingException(503, "Cannot confirm the subscription has no open invoices right now; try again later.");
    }

    // ---------------------------------------------------------------- lifecycle

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) =>
        Transition(user, id, ct, "pause",
            s => IsState(s, "active", "trialing") ? null : $"Only an active or trialing subscription can be paused (it is {s.State?.Value}).",
            t => Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, WriteOptions, t),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null),
            s => IsState(s, "on_hold"));

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) =>
        Transition(user, id, ct, "resume",
            s => IsState(s, "on_hold") ? null : $"Only a paused subscription can be resumed (it is {s.State?.Value}).",
            t => Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, WriteOptions, t),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null),
            s => !IsState(s, "on_hold"));

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) =>
        Transition(user, id, ct, "cancel",
            s => IsState(s, "canceled", "expired") ? $"The subscription is already {s.State?.Value}." : null,
            t => Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, WriteOptions, t),
                e => e.TryGetCancelSubscriptionErrorResponse(out var b)
                    ? (b.TryGetErrorListResponse1(out var l) ? Join(l) : "Maxio refused to cancel the subscription.")
                    : null),
            s => IsState(s, "canceled"));

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) =>
        Transition(user, id, ct, "restart",
            s => IsState(s, "canceled") ? null : $"Only a canceled subscription can be restarted (it is {s.State?.Value}).",
            t => Reactivate(id, t),
            s => !IsState(s, "canceled", "expired"));

    private Task<SubscriptionResponse> Reactivate(int id, CancellationToken t) =>
        Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest
                {
                    Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true),
                    PreserveBalance = true,
                },
            }, WriteOptions, t),
            e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null);

    private Task<SubscriptionDto> Transition(string user, int id, CancellationToken ct, string what,
        Func<Subscription, string?> refuse, Func<CancellationToken, Task<SubscriptionResponse>> call,
        Func<Subscription, bool> done) =>
        Guard(ct, async t =>
        {
            var sub = await Owned(id, user, t);
            var why = refuse(sub);
            if (why != null) throw new BillingException(409, why);
            var result = await WriteSub(what, id, call, done, t);
            _log.LogInformation("{What} user={User} sub={Sub} state={State}", what, user, id, result.State?.Value);
            return ToDto(result, null);
        });

    /// <summary>Runs one subscription write; on an unknown outcome re-reads the subscription and settles it.</summary>
    private async Task<Subscription> WriteSub(string what, int id,
        Func<CancellationToken, Task<SubscriptionResponse>> call, Func<Subscription, bool> done, CancellationToken t)
    {
        try
        {
            var r = await call(t);
            return r.Subscription ?? throw new BillingException(502, "Maxio returned an empty subscription.");
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            var found = await Reconcile(async () =>
            {
                var s = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
                return s != null && done(s) ? s : null;
            });
            if (found == null) throw Unknown(what, ex);
            return found;
        }
    }

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct) =>
        Guard(ct, async t =>
        {
            var plan = await RequireOffered(planHandle, t);
            var sub = await Owned(id, user, t);
            if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(409, $"The subscription is already on plan '{plan.Handle}'.");

            bool OnPlan(Subscription s) => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);
            Task<SubscriptionResponse> ChangeProduct(CancellationToken c) =>
                Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                    }, WriteOptions, c),
                    e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null);

            var state = sub.State?.Value;
            Subscription result;
            if (state is "active" or "trialing")
            {
                result = await WriteSub("switch", id, c => Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(
                    () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                        },
                    }, WriteOptions, c),
                    e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null), OnPlan, t);
            }
            else
            {
                result = await WriteSub("switch", id, ChangeProduct, OnPlan, t);
                if (state is "canceled" or "unpaid" or "trial_ended" or "expired")
                    result = await WriteSub("switch", id, c => Reactivate(id, c),
                        s => OnPlan(s) && !IsState(s, "canceled", "expired"), t);
                else if (state == "on_hold")
                    result = await WriteSub("switch", id, c => Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(
                        () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, WriteOptions, c),
                        e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null), s => OnPlan(s) && !IsState(s, "on_hold"), t);
            }

            // confirm what Maxio actually holds
            var final = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription ?? result;
            if (!OnPlan(final))
                throw new BillingException(409, $"Maxio did not move the subscription to plan '{plan.Handle}'.");
            _log.LogInformation("switch user={User} sub={Sub} plan={Plan} state={State}", user, id, plan.Handle, final.State?.Value);
            return ToDto(final, null);
        });

    // ---------------------------------------------------------------- usage

    public Task<UsageDto> GetUsage(string user, int id, string? date, CancellationToken ct) =>
        Guard(ct, async t =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required and must be a real calendar date in the form YYYY-MM-DD.");
            await Owned(id, user, t);

            var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
            var ids = comps.Select(c => c.Component)
                .Where(c => c?.ComponentId != null &&
                            (c.Kind?.Value is "metered_component" or "prepaid_usage_component"))
                .Select(c => c!.ComponentId!.Value).Distinct().ToList();

            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = since.AddDays(1);
            var rows = new List<UsageComponentDto>();
            var truncated = false;
            foreach (var cid in ids)
            {
                decimal sum = 0;
                var complete = false;
                for (var page = 1; page <= MaxOtherPages; page++)
                {
                    var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = cid,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: t);
                    foreach (var u in usages)
                    {
                        var us = u.Usage;
                        if (us?.CreatedAt == null || DateOnly.FromDateTime(us.CreatedAt.Value.DateTime) != day) continue;
                        sum += QuantityOf(us);
                    }
                    if (usages.Count < PerPage) { complete = true; break; }
                }
                if (!complete) truncated = true;
                rows.Add(new UsageComponentDto(cid, sum));
            }
            return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), rows.Sum(r => r.Quantity), rows, truncated);
        });

    private static decimal QuantityOf(Usage u)
    {
        var q = u.Quantity;
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- admin: plans

    public Task<PlanDto> CreatePlan(CreatePlanRequest req, CancellationToken ct) =>
        Guard(ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
            if (req.MonthlyPrice is not > 0 || decimal.Round(req.MonthlyPrice.Value, 2) != req.MonthlyPrice.Value)
                throw new BillingException(400, "monthlyPrice must be greater than zero with at most two decimals.");

            var brands = await _brands.ListAsync(t);
            CatalogBrand? brand = req.BrandId != null
                ? brands.FirstOrDefault(b => b.Id == req.BrandId)
                : brands.FirstOrDefault(b => string.Equals(b.Brand, req.Brand?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (brand == null)
                throw new BillingException(400, "brand must be one of the brands in the catalog: " + string.Join(", ", brands.Select(b => b.Brand)));

            var familyHandle = Slug(brand.Brand);
            var familyId = await EnsureFamily(brand.Brand, familyHandle, t);
            var handle = $"{familyHandle}-{Slug(req.Name!)}";
            if (await TryReadProduct(handle, t) != null)
                throw new BillingException(409, $"A plan with handle '{handle}' already exists.");

            var cents = (long)(req.MonthlyPrice.Value * 100m);
            var key = $"plan:{handle}";
            var unknown = false;
            await TakeClaim(key, "This plan is already being created.");
            try
            {
                try
                {
                    var created = await Typed<ProductResponse, MaxioAdvancedBilling.Errors.CreateProductError>(
                        () => _client.Products.CreateProduct(new CreateProductRequest
                        {
                            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                            Body = new CreateOrUpdateProductRequest
                            {
                                Product = new CreateOrUpdateProduct
                                {
                                    Name = req.Name!.Trim(),
                                    Handle = handle,
                                    Description = $"{req.Name.Trim()} ({brand.Brand})",
                                    PriceInCents = cents,
                                    Interval = 1,
                                    IntervalUnit = IntervalUnit.Month,
                                },
                            },
                        }, WriteOptions, t),
                        e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null);
                    return ToPlan(created.Product!, brand.Brand);
                }
                catch (Exception ex) when (IsUnknownOutcome(ex))
                {
                    var found = await Reconcile(async () =>
                    {
                        var p = await TryReadProduct(handle, t);
                        return p != null && p.PriceInCents == cents && p.Name == req.Name!.Trim() ? p : null;
                    });
                    if (found == null) { unknown = true; throw Unknown("create plan", ex); }
                    return ToPlan(found, brand.Brand);
                }
            }
            finally
            {
                if (!unknown) await ReleaseClaim(key);
            }
        });

    private async Task<int> EnsureFamily(string name, string handle, CancellationToken t)
    {
        async Task<int?> Find()
        {
            var all = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
            return all.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f?.ArchivedAt == null &&
                                     (string.Equals(f?.Handle, handle, StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(f?.Name, name, StringComparison.OrdinalIgnoreCase)))?.Id;
        }

        var id = await Find();
        if (id != null) return id.Value;

        var key = $"family:{handle}";
        var unknown = false;
        try
        {
            await TakeClaim(key, "The brand's product family is already being created.");
        }
        catch (BillingException)
        {
            // another request is creating it: use it if it has shown up
            id = await Find();
            if (id != null) return id.Value;
            throw;
        }
        try
        {
            try
            {
                var r = await Typed<ProductFamilyResponse, MaxioAdvancedBilling.Errors.CreateProductFamilyError>(
                    () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = name, Handle = handle } },
                    }, WriteOptions, t),
                    e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null);
                return r.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned a product family without an id.");
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                var found = await Reconcile(async () => (await Find())?.ToString(CultureInfo.InvariantCulture));
                if (found == null) { unknown = true; throw Unknown("create product family", ex); }
                return int.Parse(found, CultureInfo.InvariantCulture);
            }
        }
        finally
        {
            if (!unknown) await ReleaseClaim(key);
        }
    }

    private async Task<Product?> TryReadProduct(string handle, CancellationToken t)
    {
        try
        {
            return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t)).Product;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- admin: currency price

    public Task<CurrencyPriceDto> AddCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct) =>
        Guard(ct, async t =>
        {
            var currency = req.Currency?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !currency.All(char.IsLetter))
                throw new BillingException(400, "currency must be a three-letter ISO code.");
            if (req.Price is not > 0 || decimal.Truncate(req.Price.Value) != req.Price.Value || req.Price > int.MaxValue)
                throw new BillingException(400, "price must be a whole number of currency units greater than zero.");
            var price = (int)req.Price.Value;

            var product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product
                          ?? throw new BillingException(404, "Plan not found.");
            if (product.ArchivedAt != null) throw new BillingException(409, "The plan is archived.");
            var pricePointId = product.DefaultProductPricePointId
                               ?? throw new BillingException(409, "The plan has no default price point.");

            var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
            var offered = site?.NonPrimaryCurrencies ?? new List<string>();
            if (!offered.Any(c => c.Equals(currency, StringComparison.OrdinalIgnoreCase)))
                throw new BillingException(422, $"Currency {currency} is not enabled on the billing site; enabled extra currencies: " +
                                                (offered.Count == 0 ? "none" : string.Join(", ", offered)));

            async Task<ProductPricePoint?> ReadPoint() =>
                (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: t)).PricePoint;

            var point = await ReadPoint();
            if (point?.Type?.Value == "custom") throw new BillingException(409, "Custom price points cannot be priced in another currency.");
            if ((point?.TrialPriceInCents ?? 0) > 0 || (point?.InitialChargeInCents ?? 0) > 0)
                throw new BillingException(422, "The plan's price point has a trial or setup price; only plain monthly plans can be priced in another currency here.");
            if (point?.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)) == true)
                throw new BillingException(409, $"The plan already has a {currency} price.");

            async Task<CurrencyPrice?> Find() =>
                (await ReadPoint())?.CurrencyPrices?
                    .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

            var key = $"currency:{planId}:{currency}";
            var unknown = false;
            await TakeClaim(key, "This currency price is already being added.");
            try
            {
                try
                {
                    await Typed<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<CreateProductCurrencyPrice>
                                {
                                    new() { Currency = currency, Price = price, Role = CurrencyPriceRole.Baseline },
                                },
                            },
                        }, WriteOptions, t),
                        e => e.TryGetErrorArrayMapResponse1(out var b) ? Json(b.Errors) : null);
                }
                catch (Exception ex) when (IsUnknownOutcome(ex))
                {
                    var found = await Reconcile(Find);
                    if (found == null) { unknown = true; throw Unknown("add currency price", ex); }
                }

                var stored = await Find();
                return new CurrencyPriceDto(planId, currency, stored?.Price != null ? (decimal)stored.Price.Value : price);
            }
            finally
            {
                if (!unknown) await ReleaseClaim(key);
            }
        });

    // ---------------------------------------------------------------- admin: next billing date

    public Task<NextBillingDateDto> SetNextBillingDate(int id, string? date, CancellationToken ct) =>
        Guard(ct, async t =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required and must be a real calendar date in the form YYYY-MM-DD.");
            if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
                throw new BillingException(400, "The next billing date must be in the future.");

            Subscription sub;
            try
            {
                sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription
                      ?? throw new BillingException(404, "Subscription not found.");
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new BillingException(404, "Subscription not found.");
            }
            if (!IsState(sub, "active", "trialing"))
                throw new BillingException(409, $"Only an active or trialing subscription is billed again (it is {sub.State?.Value}).");

            // keep the subscription's existing time of day and offset: a bare date would mean noon site time
            var anchor = sub.CurrentPeriodEndsAt ?? new DateTimeOffset(2000, 1, 1, 12, 0, 0, TimeSpan.Zero);
            var target = new DateTimeOffset(day.ToDateTime(TimeOnly.FromTimeSpan(anchor.TimeOfDay)), anchor.Offset);

            bool Matches(Subscription s) =>
                s.CurrentPeriodEndsAt != null &&
                DateOnly.FromDateTime(s.CurrentPeriodEndsAt.Value.ToOffset(anchor.Offset).DateTime) == day;

            var result = await WriteSub("set next billing date", id, c => Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
                }, WriteOptions, c),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null), Matches, t);

            var final = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription ?? result;
            if (!Matches(final))
                throw new BillingException(409, "Maxio did not apply the requested next billing date.");
            _log.LogInformation("next-billing-date sub={Sub} date={Date}", id, day);
            return new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), final.State?.Value);
        });

    // ---------------------------------------------------------------- customers & ownership

    private static string UserKey(string user) => user.Trim().ToLowerInvariant();
    private static string CustomerReference(string user) => "eshop:" + UserKey(user);

    private async Task<int?> FindCustomerId(string user, CancellationToken t)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = CustomerReference(user) }, cancellationToken: t)).Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(string user, CancellationToken t)
    {
        var id = await FindCustomerId(user, t);
        if (id != null) return id.Value;

        var key = $"customer:{UserKey(user)}";
        var unknown = false;
        try
        {
            await TakeClaim(key, "Your billing profile is being created; try again.");
        }
        catch (BillingException)
        {
            id = await FindCustomerId(user, t);
            if (id != null) return id.Value;
            throw;
        }
        try
        {
            var at = user.IndexOf('@');
            if (at <= 0 || at == user.Length - 1)
                throw new BillingException(422, "Your user name is not an e-mail address, so a billing profile cannot be created.");
            try
            {
                var created = await Typed<CustomerResponse, MaxioAdvancedBilling.Errors.CreateCustomerError>(
                    () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = user[..at],
                                LastName = "Shopper",
                                Email = user.Trim(),
                                Reference = CustomerReference(user),
                            },
                        },
                    }, WriteOptions, t),
                    e => e.TryGetCustomerErrorResponse1(out var b) ? Json(b.Errors) : null);
                return created.Customer?.Id ?? throw new BillingException(502, "Maxio returned a customer without an id.");
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                var found = await Reconcile(async () => (await FindCustomerId(user, t))?.ToString(CultureInfo.InvariantCulture));
                if (found == null) { unknown = true; throw Unknown("create customer", ex); }
                return int.Parse(found, CultureInfo.InvariantCulture);
            }
        }
        finally
        {
            if (!unknown) await ReleaseClaim(key);
        }
    }

    /// <summary>The subscription, only if it belongs to the caller; anything else answers 404.</summary>
    private async Task<Subscription> Owned(int id, string user, CancellationToken t)
    {
        var notFound = new BillingException(404, "Subscription not found.");
        Subscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw notFound;
        }
        if (sub?.Customer?.Id == null || !string.Equals(sub.Customer.Reference, CustomerReference(user), StringComparison.Ordinal))
            throw notFound;
        var mine = await FindCustomerId(user, t);
        if (mine == null || mine != sub.Customer.Id) throw notFound;
        return sub;
    }

    private async Task<List<Subscription>> ListCustomerSubscriptions(int customerId, CancellationToken t)
    {
        var all = new List<Subscription>();
        for (var page = 1; page <= MaxOtherPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PerPage }, cancellationToken: t);
            all.AddRange(batch.Select(b => b.Subscription).Where(s => s != null)!);
            if (batch.Count < PerPage) return all;
        }
        throw new BillingException(503, "Cannot confirm whether you already have this subscription; try again later.");
    }

    // ---------------------------------------------------------------- claims

    private async Task TakeClaim(string key, string conflictMessage)
    {
        // a claim older than two minutes is a leftover of a crashed request
        var stale = DateTime.UtcNow.AddMinutes(-2);
        var old = await _db.MaxioWriteClaims.Where(c => c.ClaimKey == key && c.ClaimedAtUtc < stale).ToListAsync();
        if (old.Count > 0)
        {
            _db.MaxioWriteClaims.RemoveRange(old);
            await _db.SaveChangesAsync();
        }

        var claim = new MaxioWriteClaim { ClaimKey = key, ClaimedAtUtc = DateTime.UtcNow };
        try
        {
            _db.MaxioWriteClaims.Add(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, conflictMessage, ex);
        }
    }

    private async Task ReleaseClaim(string key)
    {
        try
        {
            var rows = await _db.MaxioWriteClaims.Where(c => c.ClaimKey == key).ToListAsync();
            if (rows.Count == 0) return;
            _db.MaxioWriteClaims.RemoveRange(rows);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not release claim {Key}; it expires after two minutes.", key);
        }
    }

    // ---------------------------------------------------------------- error plumbing

    private static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException || ex is OperationCanceledException;

    private BillingException Unknown(string what, Exception inner)
    {
        _log.LogWarning(inner, "Outcome of '{What}' is unknown after a connection failure.", what);
        return new BillingException(inner is SdkTimeoutException or OperationCanceledException ? 504 : 503,
            $"Maxio did not confirm the '{what}' request, and the outcome could not be established; check before repeating it.", inner);
    }

    /// <summary>Re-reads under the same deadline; any failure leaves the outcome unknown (null).</summary>
    private static async Task<T?> Reconcile<T>(Func<Task<T?>> reread) where T : class
    {
        try { return await reread(); }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingException)
        {
            return null;
        }
    }

    private static async Task<R> Typed<R, TErr>(Func<Task<R>> call, Func<TErr, string?> describe) where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex)
        {
            throw Refusal(ex.StatusCode, describe(ex.Error), ex);
        }
    }

    private static BillingException Refusal(HttpStatusCode status, string? reason, Exception inner)
    {
        var code = (int)status;
        if (code == 404) return new BillingException(404, reason ?? "Maxio could not find the resource.", inner);
        if (code is 401 or 403) return new BillingException(502, "The billing system is unavailable.", inner);
        if (code == 429) return new BillingException(503, "The billing system is busy; try again shortly.", inner);
        if (code is >= 400 and < 500) return new BillingException(422, "Maxio refused the request: " + (reason ?? $"HTTP {code}"), inner);
        return new BillingException(502, "The billing system failed to process the request.", inner);
    }

    private async Task<T> Guard<T>(CancellationToken caller, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
        catch (ApiException<RawError> ex)
        {
            _log.LogWarning("Maxio answered HTTP {Status}: {Call}", (int)ex.StatusCode, ex.Message);
            string? text = null;
            try { text = Trim(ex.Error.ReadAsString()); } catch { /* unreadable */ }
            throw Refusal(ex.StatusCode, ex.StatusCode == HttpStatusCode.NotFound ? "Not found at the billing system." : text, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Unreadable Maxio response (HTTP {Status})", (int)ex.StatusCode);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            _log.LogWarning("Maxio answered HTTP {Status}: {Call}", (int)ex.StatusCode, ex.Message);
            throw Refusal(ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(503, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or could not be applied");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static string? Trim(string? s) => s is { Length: > 300 } ? s[..300] : s;
    private static string Join(ErrorListResponse1 b) => Trim(string.Join("; ", b.Errors)) ?? "";
    private static string? Json(object? o) => o == null ? null : Trim(JsonSerializer.Serialize(o));

    private static bool IsState(Subscription s, params string[] states) =>
        s.State != null && states.Contains(s.State.Value);

    private static bool IsLive(Subscription s) => !IsState(s, "canceled", "expired", "failed_to_create");

    private static SubscriptionDto ToDto(Subscription s, bool? paid) =>
        new(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, paid, s.CurrentPeriodEndsAt, s.CanceledAt);

    private static PlanDto ToPlan(Product p, string brand) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m, p.Interval ?? 1, p.IntervalUnit?.Value, brand);

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) && ch < 128) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }
}
