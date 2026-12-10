using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>All subscription-billing behaviour; Maxio is the system of record.</summary>
public sealed class BillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private const int PerPage = 200;
    private const int MaxProductPages = 50;
    private const int MaxUsagePages = 20;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly Converge _converge;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, Converge converge, ILogger<BillingService> logger)
    {
        _client = client;
        _brands = brands;
        _converge = converge;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<ListPlansResponse> ListPlans() => Run(async ct =>
    {
        var (plans, truncated) = await LoadPlans(ct, includeArchived: false);
        return new ListPlansResponse { Plans = plans, Truncated = truncated };
    });

    private async Task<(List<PlanDto> Plans, bool Truncated)> LoadPlans(CancellationToken ct, bool includeArchived, bool shopperOnly = true)
    {
        var brands = (await _brands.ListAsync(ct)).Select(b => b.Brand).ToList();
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest
            {
                Page = page,
                PerPage = PerPage,
                IncludeArchived = includeArchived ? true : null,
            }, cancellationToken: ct);
            if (batch.Count == 0) break;
            foreach (var p in batch.Select(x => x.Product))
            {
                var brand = brands.FirstOrDefault(b => string.Equals(b, p.ProductFamily?.Name, StringComparison.OrdinalIgnoreCase));
                if (brand == null || p.Id == null || string.IsNullOrEmpty(p.Handle)) continue;
                if (!includeArchived && p.ArchivedAt != null) continue;
                if (shopperOnly && p.RequireCreditCard == true) continue;
                plans.Add(ToPlan(p, brand));
            }
            if (page >= MaxProductPages) { truncated = true; break; }
        }
        return (plans, truncated);
    }

    private static PlanDto ToPlan(Product p, string? brand) =>
        new(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, brand ?? p.ProductFamily?.Name, (p.PriceInCents ?? 0) / 100m, null);

    /// <summary>A handle must be one that GET /api/plans offers.</summary>
    private async Task<PlanDto> RequirePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await LoadPlans(ct, includeArchived: false);
        var plan = plans.FirstOrDefault(p => p.Handle == handle.Trim());
        if (plan != null) return plan;
        if (truncated) throw new BillingException(503, "The plan list could not be read completely; try again later.");
        throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ---------------------------------------------------------------- customers & ownership

    private async Task<Customer?> FindCustomer(string identity, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = identity }, cancellationToken: ct);
            return r.Customer.Reference == identity ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<Customer> EnsureCustomer(string identity, CancellationToken ct) =>
        _converge.Once($"customer|{identity}",
            c => FindCustomer(identity, c),
            async c =>
            {
                var local = identity.Contains('@') ? identity[..identity.IndexOf('@')] : identity;
                var r = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = "Shopper",
                            Email = identity.Contains('@') ? identity : $"{identity}@shop.invalid",
                            Reference = identity,
                        },
                    },
                }, cancellationToken: c);
                return r.Customer;
            }, ct);

    private async Task<List<Subscription>> OwnSubscriptions(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Where(s => s.Subscription != null).Select(s => s.Subscription!).ToList();
    }

    /// <summary>Returns the fresh subscription when it belongs to the shopper, else a 404 (ids of others never leak).</summary>
    private async Task<Subscription> Owned(string identity, int subscriptionId, CancellationToken ct)
    {
        var notFound = new BillingException(404, $"Subscription {subscriptionId} was not found.");
        var customer = await FindCustomer(identity, ct);
        if (customer?.Id == null) throw notFound;
        var mine = await OwnSubscriptions(customer.Id.Value, ct);
        if (mine.All(s => s.Id != subscriptionId)) throw notFound;
        return await ReadSub(subscriptionId, ct);
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription ?? throw new BillingException(502, "Billing system returned no subscription.");
    }

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> Subscribe(string identity, string? planHandle) => Run(async ct =>
    {
        var plan = await RequirePlan(planHandle, ct);
        var customer = await EnsureCustomer(identity, ct);
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var key = $"{identity}|{plan.Handle}";

        var created = await _converge.Once<Subscription>($"sub|{key}",
            async c => (await OwnSubscriptions(customer.Id!.Value, c)).FirstOrDefault(s =>
                s.Reference == key && s.Product?.Handle == plan.Handle &&
                s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired),
            async c =>
            {
                var r = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customer.Id,
                            Reference = key,
                            PaymentCollectionMethod = method,
                        },
                    },
                }, cancellationToken: c);
                return r.Subscription ?? throw new BillingException(502, "Billing system returned no subscription.");
            }, ct);
        return await ToDto(await ReadSub(created.Id!.Value, ct), ct);
    });

    // ---------------------------------------------------------------- page

    public Task<SubscriptionDto> GetSubscription(string identity, int id) => Run(async ct =>
        await ToDto(await Owned(identity, id, ct), ct));

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents == null)
            throw new BillingException(502, "The billing system did not report a balance for this subscription.");
        var paid = s.BalanceInCents <= 0
                   && s.State != SubscriptionState.PastDue && s.State != SubscriptionState.Unpaid && s.State != SubscriptionState.SoftFailure;
        if (paid && s.Id != null)
        {
            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            if (site.RelationshipInvoicingEnabled == true)
            {
                var open = await _client.Invoices.ListInvoices(new ListInvoicesRequest { SubscriptionId = s.Id, Status = InvoiceStatus.Open, PerPage = 1 }, cancellationToken: ct);
                if (open.Invoices.Count > 0) paid = false;
            }
        }
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, paid, s.BalanceInCents.Value,
            s.CurrentPeriodEndsAt, s.NextAssessmentAt);
    }

    // ---------------------------------------------------------------- state changes

    private static bool Live(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private Task<SubscriptionDto> Transition(string identity, int id, string verb, Func<Subscription, bool> done, Func<Subscription, bool> allowed,
        Func<CancellationToken, Task> act) => Run(async ct =>
    {
        var s = await Owned(identity, id, ct);
        if (done(s)) return await ToDto(s, ct);
        if (!allowed(s))
            throw new BillingException(409, $"Cannot {verb} a subscription that is {s.State?.Value ?? "in an unknown state"}.");
        try { await act(ct); }
        catch (Exception ex) when (ex is SdkException)
        {
            // refused, or the connection died: the provider's record settles what happened
            var again = await ReadSub(id, ct);
            if (done(again)) return await ToDto(again, ct);
            throw;
        }
        return await ToDto(await ReadSub(id, ct), ct);
    });

    public Task<SubscriptionDto> Pause(string identity, int id) =>
        Transition(identity, id, "pause", s => s.State == SubscriptionState.OnHold, Live,
            ct => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id, Body = new PauseRequest() }, cancellationToken: ct));

    public Task<SubscriptionDto> Resume(string identity, int id) =>
        Transition(identity, id, "resume", Live, s => s.State == SubscriptionState.OnHold,
            ct => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));

    public Task<SubscriptionDto> Cancel(string identity, int id) =>
        Transition(identity, id, "cancel", s => s.State == SubscriptionState.Canceled, s => s.State != SubscriptionState.Expired,
            ct => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id, Body = new CancellationRequest { Subscription = new CancellationOptions() } }, cancellationToken: ct));

    public Task<SubscriptionDto> Restart(string identity, int id) =>
        Transition(identity, id, "restart", Live,
            s => s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.TrialEnded || s.State == SubscriptionState.Expired,
            ct => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) },
            }, cancellationToken: ct));

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> Switch(string identity, int id, string? planHandle) => Run(async ct =>
    {
        var plan = await RequirePlan(planHandle, ct);
        var s = await Owned(identity, id, ct);
        if (s.Product?.Handle == plan.Handle && Live(s)) return await ToDto(s, ct);
        if (s.State == SubscriptionState.OnHold)
            throw new BillingException(409, "Cannot switch a subscription that is on hold; resume it first.");
        try
        {
            if (Live(s))
            {
                await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true },
                    },
                }, cancellationToken: ct);
            }
            else
            {
                // A cancelled (or otherwise ended) subscription: put it on the new plan, then bring it back to life
                // so the shopper is actually on that plan.
                if (s.Product?.Handle != plan.Handle)
                {
                    await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                    }, cancellationToken: ct);
                }
                await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) },
                }, cancellationToken: ct);
            }
        }
        catch (Exception ex) when (ex is SdkException)
        {
            var again = await ReadSub(id, ct);
            if (again.Product?.Handle == plan.Handle && Live(again)) return await ToDto(again, ct);
            throw;
        }
        return await ToDto(await ReadSub(id, ct), ct);
    });

    // ---------------------------------------------------------------- usage

    public Task<UsageResponse> Usage(string identity, int id, string? date) => Run(async ct =>
    {
        var day = ParseDate(date, "date");
        await Owned(identity, id, ct);
        var result = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);
        foreach (var c in comps.Select(x => x.Component).Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null && c.ArchivedAt == null))
        {
            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    // Maxio filters by UTC date while created_at carries the site's own offset, so ask for a window wide
                    // enough to hold every instant of that site-local day and keep only the day's rows below.
                    SinceDate = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero),
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);
                if (batch.Count == 0) break;
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt == null || u.CreatedAt.Value.Date != day) continue;
                    string? q = u.Quantity != null && u.Quantity.TryGetInt(out var qi) ? qi.ToString(CultureInfo.InvariantCulture)
                        : u.Quantity != null && u.Quantity.TryGetString(out var qs) ? qs : null;
                    entries.Add(new UsageEntryDto(u.Id, q, u.Memo, u.CreatedAt));
                }
                if (page >= MaxUsagePages) { result.Truncated = true; break; }
            }
            result.Components.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, entries));
        }
        return result;
    });

    private static DateTime ParseDate(string? date, string field)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new BillingException(400, $"{field} is required and must be a real calendar date formatted YYYY-MM-DD.");
        return d.Date;
    }

    // ---------------------------------------------------------------- staff: plans

    private static string Slug(string s)
    {
        var chars = s.Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) && ch < 128 ? ch : '-').ToArray();
        var slug = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "plan" : slug;
    }

    public Task<PlanDto> CreatePlan(CreatePlanRequest req) => Run(async ct =>
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.MonthlyPrice is null || req.MonthlyPrice < 0 || decimal.Round(req.MonthlyPrice.Value, 2) != req.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice is required, cannot be negative and has at most two decimals.");
        if (string.IsNullOrWhiteSpace(req.Brand)) throw new BillingException(400, "brand is required.");
        var catalog = (await _brands.ListAsync(ct)).Select(b => b.Brand).ToList();
        var brand = catalog.FirstOrDefault(b => string.Equals(b, req.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new BillingException(422, $"'{req.Brand}' is not a catalog brand. Brands: {string.Join(", ", catalog)}.");

        var familyHandle = Slug(brand);
        var family = await _converge.Once<ProductFamily>($"family|{familyHandle}",
            async c => (await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c))
                .Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.Handle == familyHandle && f.ArchivedAt == null),
            async c => (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand, Handle = familyHandle } },
            }, cancellationToken: c)).ProductFamily ?? throw new BillingException(502, "Billing system returned no product family."), ct);

        var priceInCents = (long)(req.MonthlyPrice.Value * 100m);
        var handle = $"{familyHandle}-{Slug(req.Name)}";
        var name = req.Name.Trim();
        var product = await _converge.Once<Product>($"product|{handle}",
            async c =>
            {
                try { return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c)).Product; }
                catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
            },
            async c => (await _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = $"handle:{familyHandle}",
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name,
                        Description = $"{brand} - {name}",
                        Handle = handle,
                        PriceInCents = priceInCents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false,
                    },
                },
            }, cancellationToken: c)).Product, ct);
        if (product.PriceInCents != priceInCents)
            throw new BillingException(409, $"A plan named '{name}' already exists for brand '{brand}' with a different price.");
        return ToPlan(product, brand);
    });

    // ---------------------------------------------------------------- staff: currency prices

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequest req) => Run(async ct =>
    {
        if (string.IsNullOrWhiteSpace(req.Currency)) throw new BillingException(400, "currency is required.");
        if (req.Price is null || req.Price < 0) throw new BillingException(400, "price is required and cannot be negative.");
        var currency = req.Currency.Trim().ToUpperInvariant();

        var (plans, truncated) = await LoadPlans(ct, includeArchived: true, shopperOnly: false);
        if (plans.All(p => p.Id != planId))
            throw truncated ? new BillingException(503, "The plan list could not be read completely; try again later.")
                            : new BillingException(404, $"Plan {planId} was not found.");

        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the site's primary currency; the plan price is already in it.");
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"Currency {currency} is not enabled on the billing site.");

        var product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct)).Product;
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");
        var key = $"currency|{planId}|{currency}";

        var cp = await _converge.Once<CurrencyPrice>(key,
            async c => await FindCurrencyPrice(planId, pricePointId, currency, req.Price.Value, exactPrice: true, c),
            async c =>
            {
                var existing = await FindCurrencyPrice(planId, pricePointId, currency, req.Price.Value, exactPrice: false, c);
                if (existing?.Id != null)
                {
                    var upd = await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)req.Price.Value }],
                        },
                    }, cancellationToken: c);
                    return upd.CurrencyPrices.First(x => x.Id == existing.Id);
                }
                var res = await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Truncate(req.Price.Value), Role = CurrencyPriceRole.Baseline }],
                    },
                }, cancellationToken: c);
                var made = res.CurrencyPrices.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase))
                           ?? throw new BillingException(502, "Billing system returned no currency price.");
                if (made.Id != null && (decimal)(made.Price ?? -1) != req.Price.Value)
                {
                    // The create call only takes whole units; set the exact price with the update call.
                    var fixedUp = await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = made.Id.Value, Price = (double)req.Price.Value }],
                        },
                    }, cancellationToken: c);
                    made = fixedUp.CurrencyPrices.FirstOrDefault(x => x.Id == made.Id) ?? made;
                }
                return made;
            }, ct);
        return new CurrencyPriceDto(planId, cp.Currency ?? currency, (decimal)(cp.Price ?? 0), cp.FormattedPrice);
    });

    private async Task<CurrencyPrice?> FindCurrencyPrice(int planId, int pricePointId, string currency, decimal price, bool exactPrice, CancellationToken ct)
    {
        var pp = await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId),
            PricePointId = PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true,
        }, cancellationToken: ct);
        var hit = pp.PricePoint.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase) && x.Role == CurrencyPriceRole.Baseline);
        if (hit == null) return null;
        return exactPrice && (decimal)(hit.Price ?? -1) != price ? null : hit;
    }

    // ---------------------------------------------------------------- staff: next billing date

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? date) => Run(async ct =>
    {
        var day = ParseDate(date, "date");
        if (day <= DateTime.UtcNow.Date) throw new BillingException(400, "date must be in the future.");
        var s = await ReadSubOr404(id, ct);
        if (!Live(s)) throw new BillingException(409, $"The next billing date can only be set on an active subscription; this one is {s.State?.Value ?? "in an unknown state"}.");
        var brands = (await _brands.ListAsync(ct)).Select(b => b.Brand).ToList();
        if (!brands.Any(b => string.Equals(b, s.Product?.ProductFamily?.Name, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(404, $"Subscription {id} is not on one of the shop's plans.");

        var offset = s.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(day.AddHours(12), offset);
        bool Done(Subscription x) => x.CurrentPeriodEndsAt != null && x.CurrentPeriodEndsAt.Value.Date == day;
        if (Done(s)) return await ToDto(s, ct);
        try
        {
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
            }, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            var again = await ReadSub(id, ct);
            if (Done(again)) return await ToDto(again, ct);
            throw;
        }
        return await ToDto(await ReadSub(id, ct), ct);
    });

    private async Task<Subscription> ReadSubOr404(int id, CancellationToken ct)
    {
        try { return await ReadSub(id, ct); }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, $"Subscription {id} was not found.");
        }
    }

    // ---------------------------------------------------------------- error boundary

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> body)
    {
        // The whole request is bounded by one budget; it is deliberately not tied to the caller's abort token,
        // so a hang-up cannot cut a write the provider is already carrying out.
        using var cts = new CancellationTokenSource(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (ApiException ex)
        {
            var (status, reason) = Translate(ex);
            _logger.Log(status >= 500 ? LogLevel.Error : LogLevel.Warning, "Maxio refused {Method} {Uri}: HTTP {Status}: {Reason}", ex.Method, ex.RequestUri?.AbsolutePath, (int)ex.StatusCode, reason);
            throw new BillingException(status, reason, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new BillingException(504, "The billing system did not answer in time; the request may or may not have been carried out. Check the subscription before retrying.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(503, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials unusable");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new BillingException(504, "The billing request took too long.", ex);
        }
    }

    private static (int Status, string Reason) Translate(ApiException ex)
    {
        var detail = Detail(ex);
        var code = (int)ex.StatusCode;
        return code switch
        {
            401 or 403 => (502, "The billing system is not available."),
            429 => (503, "The billing system is busy; try again shortly."),
            >= 500 => (502, "The billing system failed to process the request."),
            _ => (code, string.IsNullOrWhiteSpace(detail) ? $"The billing system refused the request (HTTP {code})." : detail),
        };
    }

    private static string Detail(ApiException ex)
    {
        static string L(ErrorListResponse1 l) => string.Join("; ", l.Errors);
        static string J(object o) => JsonSerializer.Serialize(o, o.GetType());
        static string R(RawError r) { var s = r.ReadAsString(); return s.Length > 300 ? s[..300] : s; }
        try
        {
            return ex switch
            {
                ApiException<RawError> e => R(e.Error),
                ApiException<CreateSubscriptionError> e => e.Error.Match(L, R),
                ApiException<CreateProductError> e => e.Error.Match(L, R),
                ApiException<CreateProductFamilyError> e => e.Error.Match(L, R),
                ApiException<UpdateSubscriptionError> e => e.Error.Match(L, R),
                ApiException<PauseSubscriptionError> e => e.Error.Match(L, R),
                ApiException<ResumeSubscriptionError> e => e.Error.Match(L, R),
                ApiException<ReactivateSubscriptionError> e => e.Error.Match(L, R),
                ApiException<MigrateSubscriptionProductError> e => e.Error.Match(L, R),
                ApiException<CreateCustomerError> e => e.Error.Match(J, R),
                ApiException<CancelSubscriptionError> e => e.Error.Match(J, R, R),
                ApiException<CreateProductCurrencyPricesError> e => e.Error.Match(J, R),
                ApiException<UpdateProductCurrencyPricesError> e => e.Error.Match(J, R),
                _ => "",
            };
        }
        catch (Exception) { return ""; }
    }
}
