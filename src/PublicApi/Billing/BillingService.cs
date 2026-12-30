using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the system of record). Every method answers with a result
/// or throws <see cref="BillingException"/> carrying the HTTP status and the reason.
/// </summary>
public class BillingService
{
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, Converge converge, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _client = client;
        _converge = converge;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plumbing

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> body, int refusal = 422)
    {
        using var cts = new CancellationTokenSource(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "Billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "Billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing system is unavailable.", ex);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing system did not answer in time.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex, refusal);
        }
    }

    private BillingException Translate(ApiException ex, int refusal)
    {
        var status = (int)ex.StatusCode;
        if (ex is ResponseDeserializationException)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body ({Status})", status);
            return status is >= 200 and < 300
                ? new BillingException(502, "Billing system returned a response that could not be processed.", ex)
                : new BillingException(status is >= 400 and < 500 ? refusal : 502, "Billing system refused the request.", ex);
        }
        var reason = Reason(ex);
        _logger.LogWarning("Maxio answered {Status}: {Reason}", status, reason);
        return status switch
        {
            404 => new BillingException(404, "Not found in the billing system." + Suffix(reason), ex),
            401 or 403 => new BillingException(502, "Billing system is unavailable.", ex),
            429 => new BillingException(503, "Billing system is busy, try again later.", ex),
            409 => new BillingException(409, reason ?? "Conflict in the billing system.", ex),
            >= 400 and < 500 => new BillingException(refusal, reason ?? "The billing system refused the request.", ex),
            _ => new BillingException(502, "Billing system failed.", ex),
        };
    }

    private static string Suffix(string? reason) => string.IsNullOrEmpty(reason) ? "" : " " + reason;

    private static string? Raw(RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            return s.Length > 300 ? s[..300] : s;
        }
        catch
        {
            return null;
        }
    }

    private static string? Fallback(ApiError e) => e.TryGetRawError(out var r) ? Raw(r) : null;

    private static string? Join(IEnumerable<string>? errors) => errors is null ? null : string.Join("; ", errors);

    private static string? Reason(ApiException ex)
    {
        return ex switch
        {
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? Join(m.Errors) : Fallback(e.Error),
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? Join(m.Errors) : Fallback(e.Error),
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? Join(m.Errors) : Fallback(e.Error),
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? Join(m.Errors) : Fallback(e.Error),
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? Join(m.Errors) : Fallback(e.Error),
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponseModel(out var m) ? Join(m.Errors) : Fallback(e.Error),
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponseModel(out var m) ? Join(m.Errors) : Fallback(e.Error),
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponseModel(out var m) ? Join(m.Errors) : Fallback(e.Error),
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponseModel(out var m) ? m.Errors?.ToString() : Fallback(e.Error),
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponseModel(out var m)
                ? string.Join("; ", (m.Errors ?? new Dictionary<string, System.Text.Json.JsonElement>()).Select(kv => $"{kv.Key}: {kv.Value}"))
                : Fallback(e.Error),
            ApiException<CancelSubscriptionError> e => Fallback(e.Error),
            ApiException<RawError> e => Raw(e.Error),
            _ => null,
        };
    }

    public static string Slug(string value)
    {
        var sb = new StringBuilder();
        foreach (var c in value.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(c) ? c : '-');
        return string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    // ---------------------------------------------------------------- shared reads

    private async Task<Dictionary<string, string>> BrandSlugs()
    {
        var brands = await _brands.ListAsync();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var b in brands)
        {
            var slug = Slug(b.Brand);
            if (slug.Length > 0) map.TryAdd(slug, b.Brand);
        }
        return map;
    }

    private static bool IsOffered(Product p, Dictionary<string, string> brands) =>
        p.ArchivedAt is null && p.RequireCreditCard != true &&
        p.ProductFamily?.Handle is { } h && brands.ContainsKey(h);

    private async Task<(List<Product> Plans, bool Truncated)> OfferedPlans(Dictionary<string, string> brands, CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct);
            foreach (var item in items)
                if (item.Product is { } p && IsOffered(p, brands)) plans.Add(p);
            if (items.Count < PerPage) return (plans, false);
        }
        return (plans, true);
    }

    private static PlanDto ToPlan(Product p, Dictionary<string, string> brands) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m,
            $"{p.Interval} {p.IntervalUnit}", brands.GetValueOrDefault(p.ProductFamily?.Handle ?? "", p.ProductFamily?.Name ?? ""));

    private async Task<Customer> EnsureCustomer(string username, CancellationToken ct)
    {
        return await _converge.Once("cust:" + username,
            async c =>
            {
                try
                {
                    var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: c);
                    return r.Customer.Reference == username ? r.Customer : null;
                }
                catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
            },
            async c =>
            {
                var user = await _users.FindByNameAsync(username);
                var email = user?.Email;
                if (string.IsNullOrWhiteSpace(email))
                    throw new BillingException(422, "The account has no email address, which billing requires.");
                var r = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = username, LastName = username, Email = email, Reference = username }
                    }
                }, cancellationToken: c);
                return r.Customer;
            }, ct);
    }

    private async Task<Subscription> Owned(string username, int id, CancellationToken ct)
    {
        Subscription? s;
        try
        {
            s = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.", ex);
        }
        if (s?.Customer?.Reference != username)
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private async Task<Subscription> Reload(int id, CancellationToken ct) =>
        (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;

    private async Task<bool> IsPaid(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is null)
            throw new BillingException(502, "The billing system did not report the subscription balance.");
        if (s.BalanceInCents > 0) return false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var r = await _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PerPage
            }, cancellationToken: ct);
            foreach (var inv in r.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            if (r.Invoices.Count < PerPage) return true;
        }
        throw new BillingException(502, "Too many invoices to determine whether the subscription is paid.");
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct) =>
        new(s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Handle, s.Product?.Name, await IsPaid(s, ct), s.NextAssessmentAt);

    // ---------------------------------------------------------------- features 1-7

    public Task<PlanListResponse> ListPlans() => Run(async ct =>
    {
        var brands = await BrandSlugs();
        var (plans, truncated) = await OfferedPlans(brands, ct);
        return new PlanListResponse(plans.Select(p => ToPlan(p, brands)).ToList(), truncated);
    });

    private async Task RequireOffered(string planHandle, CancellationToken ct)
    {
        var brands = await BrandSlugs();
        var (plans, truncated) = await OfferedPlans(brands, ct);
        if (!plans.Any(p => p.Handle == planHandle))
            throw truncated
                ? new BillingException(502, "Could not verify the plan against the full plan list.")
                : new BillingException(404, $"Plan '{planHandle}' is not available.");
    }

    public Task<SubscriptionDto> Subscribe(string username, string? planHandle) => Run(async ct =>
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        await RequireOffered(planHandle, ct);

        var customer = await EnsureCustomer(username, ct);
        var customerId = customer.Id ?? throw new BillingException(502, "Billing customer has no id.");
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var sub = await _converge.Once($"sub:{username}:{planHandle}",
            async c =>
            {
                for (var page = 1; page <= MaxPages; page++)
                {
                    var items = await _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
                    { CustomerId = customerId, Page = page, PerPage = PerPage }, cancellationToken: c);
                    foreach (var i in items)
                    {
                        var s = i.Subscription;
                        if (s?.Product?.Handle == planHandle && s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired)
                            return s;
                    }
                    if (items.Count < PerPage) return null;
                }
                throw new BillingException(502, "Too many subscriptions to settle this request.");
            },
            async c => (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method
                    }
                }
            }, cancellationToken: c)).Subscription, ct);
        _logger.LogInformation("Subscription {Id} for {User} on {Plan}", sub.Id, username, planHandle);
        return await ToDto(sub, ct);
    });

    public Task<SubscriptionDto> GetSubscription(string username, int id) => Run(async ct =>
        await ToDto(await Owned(username, id, ct), ct));

    private async Task<SubscriptionDto> Transition(string username, int id, string verb,
        Func<SubscriptionState?, bool> entryAllowed, Func<SubscriptionState?, bool> reached,
        Func<CancellationToken, Task<Subscription>> write, CancellationToken ct)
    {
        var entry = await Owned(username, id, ct);
        if (!entryAllowed(entry.State))
            throw new BillingException(409, $"Cannot {verb} a subscription that is {entry.State?.Value}.");
        var done = await _converge.Once($"subtx:{id}",
            async c =>
            {
                var s = await Reload(id, c);
                return reached(s.State) ? s : null;
            },
            write, ct);
        _logger.LogInformation("Subscription {Id} {Verb} by {User}", id, verb, username);
        return await ToDto(done, ct);
    }

    public Task<SubscriptionDto> Pause(string username, int id) => Run(ct => Transition(username, id, "pause",
        st => st != SubscriptionState.OnHold && st != SubscriptionState.Canceled && st != SubscriptionState.Expired,
        st => st == SubscriptionState.OnHold,
        async c => (await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)).Subscription, ct), 409);

    public Task<SubscriptionDto> Resume(string username, int id) => Run(ct => Transition(username, id, "resume",
        st => st == SubscriptionState.OnHold,
        st => st != SubscriptionState.OnHold,
        async c => (await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)).Subscription, ct), 409);

    public Task<SubscriptionDto> Cancel(string username, int id) => Run(ct => Transition(username, id, "cancel",
        st => st != SubscriptionState.Canceled && st != SubscriptionState.Expired,
        st => st == SubscriptionState.Canceled,
        async c => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)).Subscription, ct), 409);

    public Task<SubscriptionDto> Restart(string username, int id) => Run(ct => Transition(username, id, "restart",
        st => st == SubscriptionState.Canceled,
        st => st != SubscriptionState.Canceled,
        c => Reactivate(id, c), ct), 409);

    private async Task<Subscription> Reactivate(int id, CancellationToken ct) =>
        (await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
        }, cancellationToken: ct)).Subscription;

    public Task<SubscriptionDto> Switch(string username, int id, string? planHandle) => Run(async ct =>
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var entry = await Owned(username, id, ct);
        await RequireOffered(planHandle, ct);

        var done = await _converge.Once($"subtx:{id}",
            async c =>
            {
                var s = await Reload(id, c);
                return s.Product?.Handle == planHandle && s.State != SubscriptionState.Canceled ? s : null;
            },
            async c =>
            {
                var s = await Reload(id, c);
                if (s.State == SubscriptionState.Canceled)
                    s = await Reactivate(id, c);
                if (s.Product?.Handle != planHandle)
                    await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, cancellationToken: c);
                s = await Reload(id, c);
                if (s.Product?.Handle != planHandle)
                    throw new BillingException(502, "The billing system did not move the subscription to the new plan.");
                return s;
            }, ct);
        _logger.LogInformation("Subscription {Id} of {User} switched to {Plan} (was {State})", id, username, planHandle, entry.State?.Value);
        return await ToDto(done, ct);
    }, 409);

    public Task<UsageResponse> Usage(string username, int id, string? date) => Run(async ct =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        await Owned(username, id, ct);
        var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);
        var result = new List<ComponentUsageDto>();
        var metered = comps.Select(c => c.Component)
            .Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent)
            .DistinctBy(c => c!.ComponentId);
        foreach (var comp in metered)
        {
            var entries = new List<UsageEntryDto>();
            decimal total = 0;
            var incomplete = false;
            var truncated = true;
            for (var page = 1; page <= MaxPages; page++)
            {
                var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp!.ComponentId!.Value,
                    SinceDate = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero),
                    Page = page,
                    PerPage = PerPage
                }, cancellationToken: ct);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u?.CreatedAt is null || u.CreatedAt.Value.Date != day.Date) continue;
                    string? q = null;
                    if (u.Quantity is { } qty)
                    {
                        if (qty.TryGetInt(out var qi)) { q = qi.ToString(CultureInfo.InvariantCulture); total += qi; }
                        else if (qty.TryGetString(out var qs))
                        {
                            q = qs;
                            if (decimal.TryParse(qs, NumberStyles.Number, CultureInfo.InvariantCulture, out var qd)) total += qd; else incomplete = true;
                        }
                        else incomplete = true;
                    }
                    entries.Add(new UsageEntryDto(u.CreatedAt, q, u.Memo));
                }
                if (usages.Count < PerPage) { truncated = false; break; }
            }
            result.Add(new ComponentUsageDto(comp!.ComponentId!.Value, comp.Name, total, incomplete, entries, truncated));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    });

    // ---------------------------------------------------------------- staff features 8-10

    public Task<PlanDto> CreatePlan(string? name, decimal? price, string? brand) => Run(async ct =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
        if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price.Value)
            throw new BillingException(400, "price must be a positive monthly amount with at most 2 decimals.");

        var brands = await BrandSlugs();
        var familySlug = brands.Keys.FirstOrDefault(k => string.Equals(brands[k], brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (familySlug is null)
            throw new BillingException(422, $"Brand '{brand}' is not a brand in the catalog. Known brands: {string.Join(", ", brands.Values)}.");
        var planSlug = Slug(name);
        if (planSlug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var handle = $"{familySlug}-{planSlug}";
        var cents = (long)(price.Value * 100m);

        await _converge.Once("fam:" + familySlug,
            async c =>
            {
                var fams = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c);
                return fams.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familySlug);
            },
            async c => (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = brands[familySlug], Handle = familySlug }
                }
            }, cancellationToken: c)).ProductFamily, ct);

        var product = await _converge.Once("plan:" + handle,
            async c =>
            {
                try
                {
                    var p = (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c)).Product;
                    if (p.PriceInCents != cents || p.ProductFamily?.Handle != familySlug)
                        throw new BillingException(409, $"A plan '{handle}' already exists with a different price or brand.");
                    return p;
                }
                catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
            },
            async c => (await _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = "handle:" + familySlug,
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
                        RequireCreditCard = false
                    }
                }
            }, cancellationToken: c)).Product, ct);
        _logger.LogInformation("Plan {Handle} created or found", handle);
        return ToPlan(product, brands);
    });

    public Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price) => Run(async ct =>
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsAsciiLetter))
            throw new BillingException(400, "currency must be a 3-letter ISO code.");
        if (price is null || price <= 0 || price != decimal.Truncate(price.Value) || price > int.MaxValue)
            throw new BillingException(400, "price must be a positive whole number.");
        var code = currency.Trim().ToUpperInvariant();

        var brands = await BrandSlugs();
        Product plan;
        try
        {
            plan = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct)).Product;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Plan not found.", ex);
        }
        if (!IsOffered(plan, brands)) throw new BillingException(404, "Plan not found.");

        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the plan's primary currency.");
        var ppId = plan.DefaultProductPricePointId ?? throw new BillingException(502, "Plan has no default price point.");

        var existing = await _converge.Once($"ccy:{planId}:{code}",
            async c =>
            {
                var pp = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = planId, PricePointId = ppId, CurrencyPrices = true
                }, cancellationToken: c)).PricePoint;
                var row = pp.CurrencyPrices?.FirstOrDefault(r => string.Equals(r.Currency, code, StringComparison.OrdinalIgnoreCase));
                if (row is null) return null;
                if ((decimal?)row.Price != price)
                    throw new BillingException(409, $"The plan already has a {code} price of {row.Price}.");
                return row;
            },
            async c =>
            {
                var r = await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = ppId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }]
                    }
                }, cancellationToken: c);
                return r.CurrencyPrices.FirstOrDefault(x => string.Equals(x.Currency, code, StringComparison.OrdinalIgnoreCase))
                       ?? throw new BillingException(502, "The billing system did not confirm the currency price.");
            }, ct);
        return new CurrencyPriceDto(planId, code, (decimal)(existing.Price ?? (double)price.Value));
    });

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? date) => Run(async ct =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        Subscription s;
        try
        {
            s = await Reload(id, ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.", ex);
        }
        var st = s.State;
        if (st == SubscriptionState.Canceled || st == SubscriptionState.Expired || st == SubscriptionState.OnHold || st == SubscriptionState.Unpaid)
            throw new BillingException(409, $"A {st?.Value} subscription will not be billed.");
        var offset = s.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var siteToday = DateTimeOffset.UtcNow.ToOffset(offset).Date;
        if (day.Date <= siteToday)
            throw new BillingException(422, "The next billing date must be in the future.");
        var target = new DateTimeOffset(day.Date.AddHours(12), offset);

        await _converge.Once($"nbd:{id}:{date}",
            async c => { var cur = await Reload(id, c); return cur.CurrentPeriodEndsAt?.Date == day.Date ? cur : null; },
            async c =>
            {
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: c);
                var cur = await Reload(id, c);
                if (cur.CurrentPeriodEndsAt?.Date != day.Date)
                    throw new BillingException(502, "The billing system did not apply the new billing date.");
                return cur;
            }, ct);
        var final = await Reload(id, ct);
        _logger.LogInformation("Subscription {Id} next billing date set to {Date}", id, date);
        return await ToDto(final, ct);
    });
}
