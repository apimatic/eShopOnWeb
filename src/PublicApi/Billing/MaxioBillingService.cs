using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Errs = MaxioAdvancedBilling.Errors;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the system of record, no local state).
/// Mapping: plan = Maxio product; brand = product family <c>eshop-brand-{CatalogBrand.Id}</c>;
/// shopper = Maxio customer with reference <c>eshop-user:{lower-cased JWT name}</c>.
/// </summary>
public class MaxioBillingService
{
    public const string UserRefPrefix = "eshop-user:";
    private const string FamilyHandlePrefix = "eshop-brand-";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private const int MaxPlanPages = 50, MaxInvoicePages = 10, MaxUsagePages = 25, PerPage = 200;
    private static readonly Regex FamilyHandle = new("^eshop-brand-(\\d+)$", RegexOptions.Compiled);
    private static readonly Regex HandleShape = new("^[a-z0-9][a-z0-9_-]{0,98}$", RegexOptions.Compiled);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly Converge _converge;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        Converge converge, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _brands = brands;
        _converge = converge;
        _logger = logger;
    }

    public static string UserReference(string userName) => UserRefPrefix + userName.Trim().ToLowerInvariant();

    // ---------------------------------------------------------------- budget + error boundary

    /// <summary>One 30 s budget for the whole request. A read also stops when the caller hangs up; a write never does.</summary>
    private static async Task<T> Bounded<T>(bool write, CancellationToken aborted, Func<CancellationToken, Task<T>> body)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(aborted);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested || write)
        {
            throw new BillingException(504, "Billing system did not answer in time.", fromMaxio: true);
        }
    }

    private static BillingException Translate(int status, string? detail, Exception ex)
    {
        var text = string.IsNullOrWhiteSpace(detail) ? null : detail!.Length > 400 ? detail[..400] : detail;
        return status switch
        {
            401 or 403 => new BillingException(502, "Billing system is unavailable.", true, ex),
            429 => new BillingException(503, "Billing system is busy, try again shortly.", true, ex),
            404 => new BillingException(404, text ?? "Not found.", true, ex),
            409 => new BillingException(409, text ?? "Conflict with the current state.", true, ex),
            422 => new BillingException(422, text ?? "The billing system refused the request.", true, ex),
            >= 400 and < 500 => new BillingException(400, text ?? "The billing system refused the request.", true, ex),
            _ => new BillingException(502, "Billing system is unavailable.", true, ex),
        };
    }

    private async Task<T> Sdk<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) { throw Translate((int)ex.StatusCode, SafeRaw(ex.Error), ex); }
        catch (ResponseDeserializationException ex) { throw Translate(ex.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError ? (int)ex.StatusCode : 502, null, ex); }
        catch (ApiException ex) { throw Translate((int)ex.StatusCode, null, ex); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "Billing system did not answer in time.", true, ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "Billing system is unreachable.", true, ex); }
        catch (AuthSchemeException ex) { throw new BillingException(502, "Billing system is unavailable.", true, ex); }
    }

    /// <summary>Case A operations: the typed error body supplies the reason handed back to the caller.</summary>
    private async Task<T> Sdk<T, TError>(Func<Task<T>> call, Func<TError, string?> describe) where TError : ApiError
    {
        try { return await Sdk(call); }
        catch (BillingException ex) when (ex.InnerException is ApiException<TError> typed)
        {
            throw Translate((int)typed.StatusCode, describe(typed.Error), typed);
        }
    }

    private static string? SafeRaw(RawError raw)
    {
        try { return raw.ReadAsString(); } catch { return null; }
    }

    private static string? Join(IReadOnlyList<string>? list) => list is { Count: > 0 } ? string.Join("; ", list) : null;

    private async Task<T?> OrNull<T>(Func<Task<T>> call) where T : class
    {
        try { return await call(); }
        catch (BillingException ex) when (ex.Status == 404 && ex.FromMaxio) { return null; }
    }

    // ---------------------------------------------------------------- plans

    private record Offered(Product Product, CatalogBrand Brand);

    private async Task<(List<Offered> Plans, bool Truncated)> OfferedPlansCore(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id);
        var result = new List<Offered>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { truncated = true; break; }
            var items = await Sdk(() => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct));
            foreach (var item in items)
            {
                var p = item.Product;
                var m = p.ProductFamily?.Handle is { } h ? FamilyHandle.Match(h) : null;
                if (m is { Success: true } && p.ArchivedAt is null && p.Id is not null && p.Handle is not null
                    && brands.TryGetValue(int.Parse(m.Groups[1].Value), out var brand))
                    result.Add(new Offered(p, brand));
            }
            if (items.Count < PerPage) break;
        }
        return (result, truncated);
    }

    private static PlanDto ToDto(Product p, CatalogBrand b) => new(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, p.PriceInCents ?? 0,
        (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value, b.Brand, b.Id);

    public Task<PlanListDto> ListPlans(CancellationToken aborted) => Bounded(false, aborted, async ct =>
    {
        var (plans, truncated) = await OfferedPlansCore(ct);
        return new PlanListDto(plans.Select(o => ToDto(o.Product, o.Brand)).OrderBy(p => p.Name).ToList(), truncated);
    });

    private async Task<Offered> RequireOffered(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlansCore(ct);
        var hit = plans.FirstOrDefault(p => string.Equals(p.Product.Handle, planHandle.Trim(), StringComparison.Ordinal));
        if (hit is null)
            throw new BillingException(truncated ? 503 : 404, truncated ? "Could not verify the plan list, try again." : $"Plan '{planHandle}' is not available.");
        return hit;
    }

    // ---------------------------------------------------------------- customers and ownership

    private async Task<Customer> EnsureCustomer(string userName, CancellationToken ct)
    {
        var reference = UserReference(userName);
        var email = userName.Trim();
        if (!email.Contains('@')) throw new BillingException(400, "This account has no email address, so it cannot be billed.");
        return await _converge.Once("customer:" + reference,
            async c => (await OrNull(() => Sdk(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: c))))?.Customer,
            async c =>
            {
                var created = await Sdk<CustomerResponse, Errs.CreateCustomerError>(
                    () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = email.Split('@')[0],
                                LastName = "Shopper",
                                Email = email,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: c),
                    e => e.TryGetCustomerErrorResponse1(out var b) ? JsonSerializer.Serialize(b) : null);
                return created.Customer;
            }, ct);
    }

    private async Task<Subscription> Read(int id, CancellationToken ct)
    {
        var r = await Sdk(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "Billing system returned an empty subscription.");
    }

    /// <summary>Reads the subscription and requires it to belong to the caller; a stranger's id answers exactly like a missing one.</summary>
    private async Task<Subscription> Owned(string userName, int id, CancellationToken ct)
    {
        var sub = await OrNull(() => Read(id, ct));
        if (sub is null || !string.Equals(sub.Customer?.Reference, UserReference(userName), StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static bool IsEnded(Subscription s) => s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired;

    // ---------------------------------------------------------------- subscribe / read

    public Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken aborted) => Bounded(true, aborted, async ct =>
    {
        var plan = await RequireOffered(planHandle, ct);
        var customer = await EnsureCustomer(userName, ct);
        var custRef = UserReference(userName);
        var subRef = $"eshop-sub:{custRef}:{plan.Product.Handle}";
        var sub = await _converge.Once("sub:" + subRef,
            async c =>
            {
                var list = await Sdk(() => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: c));
                return list.Select(x => x.Subscription).FirstOrDefault(s => s is not null && s.Reference == subRef);
            },
            async c =>
            {
                var created = await Sdk<SubscriptionResponse, Errs.CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Product.Handle,
                                CustomerReference = custRef,
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                                Reference = subRef,
                            },
                        },
                    }, cancellationToken: c),
                    e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);
                return created.Subscription ?? throw new BillingException(502, "Billing system returned an empty subscription.");
            }, ct);
        if (IsEnded(sub))
            throw new BillingException(409, "You already had this plan and cancelled it; restart that subscription instead.");
        return await ToDto(sub, ct);
    });

    public Task<SubscriptionDto> GetSubscription(string userName, int id, CancellationToken aborted) => Bounded(false, aborted, async ct =>
        await ToDto(await Owned(userName, id, ct), ct));

    private Site? _site;

    private async Task<Site> ReadSite(CancellationToken ct) =>
        _site ??= (await Sdk(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        // paid: the shopper owes nothing — no balance, no open invoice with an amount due, and not in a dunning/unpaid state.
        var paid = (s.BalanceInCents ?? 0) <= 0
                   && s.State != SubscriptionState.PastDue && s.State != SubscriptionState.Unpaid
                   && s.State != SubscriptionState.SoftFailure && s.State != SubscriptionState.Suspended;
        var complete = true;
        if (paid && (await ReadSite(ct)).RelationshipInvoicingEnabled == true)
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxInvoicePages) { complete = false; paid = false; break; }
                var inv = (await Sdk(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PerPage,
                }, cancellationToken: ct))).Invoices;
                if (inv.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0))
                {
                    paid = false;
                    break;
                }
                if (inv.Count < PerPage) break;
            }
        }
        return new SubscriptionDto(s.Id!.Value, s.State?.Value ?? "unknown", s.Product?.Handle, s.Product?.Name, s.Product?.PriceInCents,
            s.BalanceInCents ?? 0, paid, complete, s.NextProductHandle, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    // ---------------------------------------------------------------- state changes

    /// <summary>Find by target state; write; after a refusal or a dropped call, find again.</summary>
    private Task<Subscription> Settle(int id, Func<Subscription, bool> done, Func<CancellationToken, Task<Subscription?>> write, CancellationToken ct) =>
        _converge.Once("subscription:" + id,
            async c => { var s = await Read(id, c); return done(s) ? s : null; },
            async c => (await write(c)) ?? await Read(id, c), ct);

    public Task<SubscriptionDto> Pause(string userName, int id, CancellationToken aborted) => Bounded(true, aborted, async ct =>
    {
        var s = await Owned(userName, id, ct);
        if (IsEnded(s)) throw new BillingException(409, "A cancelled subscription cannot be paused.");
        var after = await Settle(id, x => x.State == SubscriptionState.OnHold,
            async c => (await Sdk<SubscriptionResponse, Errs.PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null)).Subscription, ct);
        return await ToDto(after, ct);
    });

    public Task<SubscriptionDto> Resume(string userName, int id, CancellationToken aborted) => Bounded(true, aborted, async ct =>
    {
        var s = await Owned(userName, id, ct);
        if (IsEnded(s)) throw new BillingException(409, "A cancelled subscription cannot be resumed; restart it instead.");
        var after = await Settle(id, x => x.State != SubscriptionState.OnHold,
            async c => (await Sdk<SubscriptionResponse, Errs.ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null)).Subscription, ct);
        return await ToDto(after, ct);
    });

    public Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken aborted) => Bounded(true, aborted, async ct =>
    {
        await Owned(userName, id, ct);
        var after = await Settle(id, x => x.State == SubscriptionState.Canceled,
            async c => (await Sdk<SubscriptionResponse, Errs.CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? JsonSerializer.Serialize(b) : null)).Subscription, ct);
        return await ToDto(after, ct);
    });

    private async Task<Subscription?> Reactivate(int id, CancellationToken c) =>
        (await Sdk<SubscriptionResponse, Errs.ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true },
            }, cancellationToken: c),
            e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null)).Subscription;

    public Task<SubscriptionDto> Restart(string userName, int id, CancellationToken aborted) => Bounded(true, aborted, async ct =>
    {
        await Owned(userName, id, ct);
        var after = await Settle(id, x => !IsEnded(x), c => Reactivate(id, c), ct);
        return await ToDto(after, ct);
    });

    public Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken aborted) => Bounded(true, aborted, async ct =>
    {
        var plan = await RequireOffered(planHandle, ct);
        await Owned(userName, id, ct);
        var target = plan.Product.Handle;
        var after = await _converge.Once("subscription:" + id,
            async c =>
            {
                var s = await Read(id, c);
                return s.Product?.Handle == target && !IsEnded(s) ? s : null;
            },
            async c =>
            {
                var s = await Read(id, c);
                if (IsEnded(s) || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.TrialEnded)
                    await Reactivate(id, c);
                var migrated = await Sdk<SubscriptionResponse, Errs.MigrateSubscriptionProductError>(
                    () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target } },
                    }, cancellationToken: c),
                    e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);
                return migrated.Subscription ?? await Read(id, c);
            }, ct);
        return await ToDto(after, ct);
    });

    // ---------------------------------------------------------------- usage for a day

    public Task<UsageDto> Usage(string userName, int id, string? date, CancellationToken aborted) => Bounded(false, aborted, async ct =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must look like YYYY-MM-DD.");
        await Owned(userName, id, ct);
        var components = await Sdk(() => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var rows = new List<UsageComponentDto>();
        var cut = new List<int>();
        foreach (var comp in components.Select(c => c.Component).Where(c => c?.Kind == ComponentKind.MeteredComponent && c.ComponentId is not null))
        {
            decimal sum = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) { cut.Add(comp!.ComponentId!.Value); break; }
                var usages = await Sdk(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage).Where(u => u?.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) == day))
                    sum += QuantityOf(u!);
                if (usages.Count < PerPage) break;
            }
            rows.Add(new UsageComponentDto(comp!.ComponentId!.Value, comp.ComponentHandle, comp.Name, comp.UnitName, sum));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd"), rows.Sum(r => r.Quantity), rows, cut.Count > 0, cut);
    });

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > 90 ? s[..90].Trim('-') : s;
    }

    public Task<PlanDto> CreatePlan(CreatePlanRequestBody body, CancellationToken aborted) => Bounded(true, aborted, async ct =>
    {
        if (string.IsNullOrWhiteSpace(body.Name)) throw new BillingException(400, "name is required.");
        if (body.MonthlyPrice is null or <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        if (body.CatalogBrandId is null && string.IsNullOrWhiteSpace(body.Brand)) throw new BillingException(400, "brand is required.");
        var cents = decimal.Round(body.MonthlyPrice.Value * 100m, 0, MidpointRounding.AwayFromZero);
        if (cents < 1 || cents > int.MaxValue) throw new BillingException(400, "monthlyPrice is out of range.");
        var all = await _brands.ListAsync(ct);
        var brand = body.CatalogBrandId is { } bid
            ? all.FirstOrDefault(b => b.Id == bid)
            : all.FirstOrDefault(b => string.Equals(b.Brand, body.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null) throw new BillingException(400, "brand is not one of the brands in the catalog.");
        var handle = string.IsNullOrWhiteSpace(body.Handle) ? Slug(body.Name) : body.Handle.Trim();
        if (!HandleShape.IsMatch(handle)) throw new BillingException(400, "handle must be lower-case letters, digits, '-' or '_'.");

        var familyHandle = FamilyHandlePrefix + brand.Id;
        var family = await _converge.Once("family:" + familyHandle,
            async c => (await Sdk(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c)))
                .Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle),
            async c => (await Sdk<ProductFamilyResponse, Errs.CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle } },
                }, cancellationToken: c),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null)).ProductFamily,
            ct) ?? throw new BillingException(502, "Billing system returned an empty product family.");

        var product = await _converge.Once("product:" + handle,
            async c => (await OrNull(() => Sdk(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c))))?.Product,
            async c => (await Sdk<ProductResponse, Errs.CreateProductError>(
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = body.Name.Trim(),
                            Description = body.Name.Trim(),
                            Handle = handle,
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, cancellationToken: c),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null)).Product,
            ct) ?? throw new BillingException(502, "Billing system returned an empty product.");

        if (product.ProductFamily?.Handle != familyHandle || product.PriceInCents != (long)cents || product.ArchivedAt is not null)
            throw new BillingException(409, $"A plan with handle '{handle}' already exists with a different brand or price.");
        return ToDto(product, brand);
    });

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequestBody body, CancellationToken aborted) => Bounded(true, aborted, async ct =>
    {
        if (string.IsNullOrWhiteSpace(body.Currency)) throw new BillingException(400, "currency is required.");
        if (body.Price is null or <= 0) throw new BillingException(400, "price must be greater than zero.");
        var price = body.Price.Value;
        var currency = body.Currency.Trim().ToUpperInvariant();
        var (plans, _) = await OfferedPlansCore(ct);
        var plan = plans.FirstOrDefault(p => p.Product.Id == planId) ?? throw new BillingException(404, "Plan not found.");
        var pricePointId = plan.Product.DefaultProductPricePointId ?? throw new BillingException(422, "Plan has no default price point.");

        async Task<CurrencyPrice?> Find(CancellationToken c)
        {
            var pp = (await Sdk(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true,
            }, cancellationToken: c))).PricePoint;
            return pp.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }

        var existing = await Find(ct);
        if (existing?.Price is { } cur && (decimal)cur == price)
            return new CurrencyPriceDto(planId, currency, price);

        await _converge.Once<object>("currency:" + planId + ":" + currency,
            async c => { var f = await Find(c); return f?.Price is { } p && (decimal)p == price ? f : null; },
            async c =>
            {
                if (existing is { Id: { } existingId })
                {
                    await Sdk<CurrencyPricesResponse, Errs.UpdateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price }],
                            },
                        }, cancellationToken: c),
                        e => e.TryGetErrorArrayMapResponse1(out var b) ? JsonSerializer.Serialize(b) : null);
                    return new object();
                }
                await Sdk<CurrencyPricesResponse, Errs.CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice
                            {
                                Currency = currency,
                                Price = CurrencyPriceUnits(price),
                                Role = CurrencyPriceRole.Baseline,
                            }],
                        },
                    }, cancellationToken: c),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? JsonSerializer.Serialize(b) : null);
                // The create call carries whole units only; a fractional price is set exactly with the update call.
                if (CurrencyPriceUnits(price) != price && await Find(c) is { Id: { } createdId })
                {
                    await Sdk<CurrencyPricesResponse, Errs.UpdateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = createdId, Price = (double)price }],
                            },
                        }, cancellationToken: c),
                        e => e.TryGetErrorArrayMapResponse1(out var b) ? JsonSerializer.Serialize(b) : null);
                }
                return new object();
            }, ct);
        return new CurrencyPriceDto(planId, currency, price);
    });

    // The create call's price member is an int (whole currency units).
    private static int CurrencyPriceUnits(decimal price) => (int)decimal.Round(price, 0, MidpointRounding.AwayFromZero);

    // ---------------------------------------------------------------- staff: next billing date

    public Task<NextBillingDateDto> SetNextBillingDate(int id, DateOnly? date, CancellationToken aborted) => Bounded(true, aborted, async ct =>
    {
        if (date is null) throw new BillingException(400, "date is required (YYYY-MM-DD).");
        var s = await OrNull(() => Read(id, ct));
        if (s is null || s.Customer?.Reference?.StartsWith(UserRefPrefix, StringComparison.Ordinal) != true)
            throw new BillingException(404, "Subscription not found.");
        if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing && s.State != SubscriptionState.PastDue)
            throw new BillingException(409, $"A subscription that is {s.State?.Value} is not billed, so it has no next billing date to set.");
        if (s.CurrentPeriodEndsAt is not { } ends)
            throw new BillingException(409, "The subscription has no billing period to move.");
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(ends.Offset).DateTime);
        if (date <= today) throw new BillingException(400, "date must be in the future.");
        var target = new DateTimeOffset(date.Value.ToDateTime(new TimeOnly(12, 0)), ends.Offset);

        bool IsDone(Subscription x) => x.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == date;

        var after = await Settle(id, IsDone, async c => (await Sdk<SubscriptionResponse, Errs.UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
            }, cancellationToken: c),
            e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null)).Subscription, ct);
        if (!IsDone(after))
            throw new BillingException(409, "The billing system did not accept that billing date.");
        return new NextBillingDateDto(id, date.Value.ToString("yyyy-MM-dd"), after.State?.Value ?? "unknown");
    });
}
