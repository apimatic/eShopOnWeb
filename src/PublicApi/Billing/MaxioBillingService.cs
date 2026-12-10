using System;
using System.Collections.Concurrent;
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

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Subscription billing on top of Maxio (the system of record). Every failure leaves as a <see cref="BillingException"/>.</summary>
public class MaxioBillingService
{
    private const string FAMILY_PREFIX = "eshop-brand-";
    private const int MAX_PAGES = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly ConcurrentDictionary<string, Task<object>> InFlight = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, Converge converge,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<ListPlansResponse> ListPlansAsync(CancellationToken requestAborted) =>
        Guard(async ct =>
        {
            var (plans, truncated) = await OfferedPlansAsync(ct);
            return new ListPlansResponse(plans, truncated);
        }, requestAborted);

    private async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlansAsync(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var families = (await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct))
            .Select(f => f.ProductFamily).Where(f => f != null).ToList();

        var plans = new List<PlanDto>();
        var truncated = false;
        foreach (var brand in brands)
        {
            var family = families.FirstOrDefault(f => f!.Handle == FAMILY_PREFIX + brand.Id && f.ArchivedAt == null && f.Id != null);
            if (family == null) continue;

            var page = 1;
            while (true)
            {
                var products = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Page = page,
                    PerPage = 200,
                }, cancellationToken: ct);

                foreach (var pr in products.Select(p => p.Product))
                {
                    if (pr?.Id == null || pr.Handle == null || pr.ArchivedAt != null) continue;
                    plans.Add(ToPlan(pr, brand));
                }

                if (products.Count < 200) break;
                if (++page > MAX_PAGES) { truncated = true; break; }
            }
        }
        return (plans, truncated);
    }

    private static PlanDto ToPlan(Product p, CatalogBrand brand) =>
        new(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, p.Description, (p.PriceInCents ?? 0) / 100m, brand.Id, brand.Brand);

    private async Task<PlanDto> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => p.Handle == handle);
        if (plan != null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalog is temporarily unavailable.");
        throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ----------------------------------------------------------- customers

    private static string CallerRef(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no identity.");
        return name;
    }

    private Task<CustomerResponse> EnsureCustomerAsync(string customerRef, CancellationToken ct)
    {
        if (!customerRef.Contains('@'))
            throw new BillingException(403, "The account has no email address, so it cannot hold subscriptions.");

        return _converge.Once("customer:" + customerRef,
            async c =>
            {
                try { return await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = customerRef }, cancellationToken: c); }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
            },
            c => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = customerRef[..customerRef.IndexOf('@')],
                        LastName = "Shopper",
                        Email = customerRef,
                        Reference = customerRef,
                    },
                },
            }, cancellationToken: c),
            ct);
    }

    // -------------------------------------------------------- subscriptions

    public Task<SubscriptionDto> SubscribeAsync(string? caller, string? planHandle, CancellationToken requestAborted) =>
        Guard(async ct =>
        {
            var customerRef = CallerRef(caller);
            var plan = await RequireOfferedPlanAsync(planHandle, ct);
            var customer = await EnsureCustomerAsync(customerRef, ct);
            var customerId = customer.Customer.Id ?? throw new BillingException(502, "Maxio returned a customer without an id.");
            var key = customerRef + "|" + plan.Handle;

            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var sub = await _converge.Once("sub:" + key,
                async c => (await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: c))
                    .FirstOrDefault(s => s.Subscription?.Reference == key),
                c => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = key,
                        },
                    },
                }, cancellationToken: c),
                ct);

            if (sub.Subscription.State == SubscriptionState.Canceled)
                throw new BillingException(409, "You already have a canceled subscription to this plan; restart it instead.");
            return await ToDtoAsync(sub.Subscription, ct);
        }, requestAborted, write: true);

    public Task<SubscriptionDto> GetAsync(string? caller, int id, CancellationToken requestAborted) =>
        Guard(async ct => await ToDtoAsync(await OwnedAsync(caller, id, ct), ct), requestAborted);

    private async Task<Subscription> OwnedAsync(string? caller, int id, CancellationToken ct)
    {
        var customerRef = CallerRef(caller);
        Subscription? sub;
        try { sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription; }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { sub = null; }
        if (sub?.Customer?.Reference == null || !string.Equals(sub.Customer.Reference, customerRef, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
    {
        var owed = (s.BalanceInCents ?? 0) > 0;
        if (!owed && s.Id != null)
        {
            // Open invoices with an amount due also count as money owed.
            var open = await _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = s.Id,
                Status = InvoiceStatus.Open,
                PerPage = 200,
            }, cancellationToken: ct);
            owed = open.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) && d > 0);
        }
        if (s.State == SubscriptionState.PastDue || s.State == SubscriptionState.Unpaid
            || s.State == SubscriptionState.Suspended || s.State == SubscriptionState.SoftFailure)
            owed = true;

        return new SubscriptionDto(s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Handle, s.Product?.Name,
            !owed, Math.Max(0, (s.BalanceInCents ?? 0)) / 100m, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    public Task<SubscriptionDto> PauseAsync(string? caller, int id, CancellationToken requestAborted) =>
        Transition(caller, id, "pause", requestAborted, async (sub, ct) =>
        {
            if (sub.State == SubscriptionState.OnHold) return sub; // already carried out
            RequireState(sub, "pause", SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue,
                SubscriptionState.SoftFailure, SubscriptionState.Assessing);
            return (await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        });

    public Task<SubscriptionDto> ResumeAsync(string? caller, int id, CancellationToken requestAborted) =>
        Transition(caller, id, "resume", requestAborted, async (sub, ct) =>
        {
            if (sub.State != SubscriptionState.OnHold && sub.State != SubscriptionState.Paused)
                throw new BillingException(409, "The subscription is not paused.");
            return (await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        });

    public Task<SubscriptionDto> CancelAsync(string? caller, int id, CancellationToken requestAborted) =>
        Transition(caller, id, "cancel", requestAborted, async (sub, ct) =>
        {
            if (sub.State == SubscriptionState.Canceled) return sub; // already carried out
            return (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        });

    public Task<SubscriptionDto> RestartAsync(string? caller, int id, CancellationToken requestAborted) =>
        Transition(caller, id, "restart", requestAborted, async (sub, ct) =>
        {
            if (sub.State != SubscriptionState.Canceled)
                throw new BillingException(409, "The subscription is not canceled.");
            return (await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = Resume.Bool(true) },
            }, cancellationToken: ct)).Subscription;
        });

    public Task<SubscriptionDto> SwitchAsync(string? caller, int id, string? planHandle, CancellationToken requestAborted) =>
        Transition(caller, id, "switch:" + planHandle, requestAborted, async (sub, ct) =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, ct);
            if (sub.Product?.Handle == plan.Handle) return sub; // already on that plan
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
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
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                }, cancellationToken: ct);
            }
            // read back: the product must really be the new plan
            var back = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
            if (back.Product?.Handle != plan.Handle)
                throw new BillingException(502, "Maxio did not move the subscription to the requested plan.");
            return back;
        });

    private static void RequireState(Subscription sub, string action, params SubscriptionState[] allowed)
    {
        if (sub.State == null || !allowed.Any(a => a == sub.State))
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' cannot be {action}d.");
    }

    /// <summary>Owner check + single-flight per (subscription, action): concurrent duplicates share one Maxio write and all get its success.</summary>
    private Task<SubscriptionDto> Transition(string? caller, int id, string action, CancellationToken requestAborted,
        Func<Subscription, CancellationToken, Task<Subscription>> act) =>
        Guard(async ct =>
        {
            var owned = await OwnedAsync(caller, id, ct); // 404 for a stranger, before anything is written
            var key = $"{id}:{action}";
            var task = InFlight.GetOrAdd(key, _ => Task.Run<object>(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(Budget);
                    var after = await act(owned, cts.Token);
                    return await ToDtoAsync(after, cts.Token);
                }
                finally { InFlight.TryRemove(key, out Task<object>? removed); }
            }));
            return (SubscriptionDto)await task;
        }, requestAborted, write: true);

    // ---------------------------------------------------------------- usage

    public Task<UsageResponse> UsageAsync(string? caller, int id, string? date, CancellationToken requestAborted) =>
        Guard(async ct =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date must be a real calendar date formatted yyyy-MM-dd.");
            await OwnedAsync(caller, id, ct);

            var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);
            var result = new List<UsageComponentDto>();
            var truncated = false;
            foreach (var c in comps.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent && x.ArchivedAt == null))
            {
                decimal sum = 0;
                var page = 1;
                while (true)
                {
                    var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                        // Maxio filters on its own day boundaries, which need not match the site offset shown in created_at:
                        // ask for a window one day wider on each side, then keep only usages whose created_at falls on `day`.
                        SinceDate = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        UntilDate = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        Page = page,
                        PerPage = 200,
                    }, cancellationToken: ct);

                    foreach (var u in usages.Select(x => x.Usage))
                    {
                        if (u == null) continue;
                        if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                        sum += QuantityOf(u.Quantity);
                    }
                    if (usages.Count < 200) break;
                    if (++page > MAX_PAGES) { truncated = true; break; }
                }
                result.Add(new UsageComponentDto(c!.ComponentId!.Value, c.ComponentHandle, c.Name, sum));
            }
            return new UsageResponse(id, date!, result, result.Sum(r => r.Quantity), truncated);
        }, requestAborted);

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------ admin: plans

    public Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, int brandId, CancellationToken requestAborted) =>
        Guard(async ct =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
            if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
                throw new BillingException(422, "monthlyPrice must be positive with at most two decimals.");
            var brand = await _brands.GetByIdAsync(brandId, ct);
            if (brand == null) throw new BillingException(422, $"Brand {brandId} is not in the catalog.");

            var cents = (long)(monthlyPrice * 100m);
            var family = await EnsureFamilyAsync(brand, ct);
            var slug = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
            if (slug.Length == 0) throw new BillingException(422, "name must contain letters or digits.");
            var handle = $"eshop-{brand.Id}-{slug}";

            var product = await _converge.Once("plan:" + handle,
                async c =>
                {
                    try { return await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c); }
                    catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
                },
                c => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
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
                        },
                    },
                }, cancellationToken: c),
                ct);

            var p = product.Product;
            if (p.ProductFamily?.Handle != family.Handle || p.PriceInCents != cents)
                throw new BillingException(409, "A plan with that name already exists for this brand with a different price.");
            return ToPlan(p, brand);
        }, requestAborted, write: true);

    private async Task<ProductFamily> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FAMILY_PREFIX + brand.Id;
        var response = await _converge.Once("family:" + handle,
            async c =>
            {
                var fams = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c);
                return fams.FirstOrDefault(f => f.ProductFamily?.Handle == handle && f.ProductFamily.Id != null);
            },
            c => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } },
            }, cancellationToken: c),
            ct);
        return response.ProductFamily;
    }

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken requestAborted) =>
        Guard(async ct =>
        {
            if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
            currency = currency.Trim().ToUpperInvariant();
            if (price <= 0 || decimal.Round(price, 2) != price)
                throw new BillingException(422, "price must be positive with at most two decimals.");

            Product product;
            try { product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct)).Product; }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { throw new BillingException(404, "Plan not found."); }
            if (product.ProductFamily?.Handle?.StartsWith(FAMILY_PREFIX, StringComparison.Ordinal) != true || product.ArchivedAt != null)
                throw new BillingException(404, "Plan not found.");

            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(422, $"{currency} is the shop's base currency; the plan's own price applies.");
            if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
                throw new BillingException(422, $"{currency} is not a currency enabled on the billing site.");

            var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");
            var existing = await ReadCurrencyPriceAsync(planId, pricePointId, currency, ct);
            if (existing == null)
            {
                await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Floor(price), Role = CurrencyPriceRole.Baseline }],
                    },
                }, cancellationToken: ct);
                existing = await ReadCurrencyPriceAsync(planId, pricePointId, currency, ct);
            }
            if (existing?.Id != null && (decimal?)existing.Price != price)
            {
                await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price }] },
                }, cancellationToken: ct);
                existing = await ReadCurrencyPriceAsync(planId, pricePointId, currency, ct);
            }
            if (existing == null || (decimal?)existing.Price != price)
                throw new BillingException(502, "Maxio did not store the requested currency price.");
            return new CurrencyPriceDto(planId, currency, price);
        }, requestAborted, write: true);

    private async Task<CurrencyPrice?> ReadCurrencyPriceAsync(int planId, int pricePointId, string currency, CancellationToken ct)
    {
        var pp = await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId),
            PricePointId = PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true,
        }, cancellationToken: ct);
        return pp.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------- admin: next billing date

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken requestAborted) =>
        Guard(async ct =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date must be a real calendar date formatted yyyy-MM-dd.");

            Subscription sub;
            try { sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription; }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { throw new BillingException(404, "Subscription not found."); }
            if (string.IsNullOrEmpty(sub.Customer?.Reference))
                throw new BillingException(404, "Subscription not found.");
            if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing && sub.State != SubscriptionState.PastDue
                && sub.State != SubscriptionState.Assessing && sub.State != SubscriptionState.SoftFailure)
                throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' is not billed on a schedule.");

            var anchor = sub.CurrentPeriodEndsAt ?? throw new BillingException(409, "The subscription has no current billing period.");
            if (DateOnly.FromDateTime(anchor.DateTime) == day) return await ToDtoAsync(sub, ct);
            var todayLocal = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(anchor.Offset).DateTime);
            if (day <= todayLocal) throw new BillingException(422, "The next billing date must be in the future.");

            var at = new DateTimeOffset(day.ToDateTime(TimeOnly.FromDateTime(anchor.DateTime)), anchor.Offset);
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: ct);

            var back = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
            if (back.CurrentPeriodEndsAt is not { } got || DateOnly.FromDateTime(got.DateTime) != day)
                throw new BillingException(502, "Maxio did not apply the requested billing date.");
            return await ToDtoAsync(back, ct);
        }, requestAborted, write: true);

    // ------------------------------------------------------- error boundary

    /// <summary>One budget per request; a write runs on the budget alone so a hang-up cannot cut it mid-flight.</summary>
    private async Task<T> Guard<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted, bool write = false)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Unreadable Maxio response ({Status})", (int)ex.StatusCode);
            throw new BillingException(502, "The billing provider returned a response that could not be processed.");
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var detail = Detail(ex);
            _logger.LogWarning("Maxio answered {Status} for {Method}: {Detail}", status, ex.Method, detail);
            throw status switch
            {
                404 => new BillingException(404, "Not found."),
                401 or 403 => new BillingException(502, "Billing provider is unavailable."),
                429 or >= 500 => new BillingException(503, "Billing provider is temporarily unavailable."),
                _ => new BillingException(422, detail ?? "The billing provider rejected the request."),
            };
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable or timed out");
            throw new BillingException(503, "The billing provider did not answer; please retry.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(500, "Billing is not configured correctly.");
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(503, "The billing provider did not answer in time; please retry.");
        }
    }

    private static string? Detail(ApiException ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => string.Join("; ", l.Errors),
        ApiException<UpdateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => string.Join("; ", l.Errors),
        ApiException<PauseSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => string.Join("; ", l.Errors),
        ApiException<ResumeSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => string.Join("; ", l.Errors),
        ApiException<ReactivateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => string.Join("; ", l.Errors),
        ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponse1(out var l) => string.Join("; ", l.Errors),
        ApiException<CreateProductError> e when e.Error.TryGetErrorListResponse1(out var l) => string.Join("; ", l.Errors),
        ApiException<CreateProductFamilyError> e when e.Error.TryGetErrorListResponse1(out var l) => string.Join("; ", l.Errors),
        _ => null,
    };
}
