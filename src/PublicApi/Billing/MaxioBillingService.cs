using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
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

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>All Maxio calls for the billing endpoints. Maxio is the system of record; nothing is cached here.</summary>
public class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);
    // In-flight claims: a second identical write is refused before it reaches Maxio.
    private static readonly ConcurrentDictionary<string, DateTime> Claims = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> users,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _users = users;
        _brands = brands;
        _logger = logger;
    }

    // ---------- plumbing ----------

    public static string ReferenceFor(string userName) => userName.Trim().ToLowerInvariant();

    private static CancellationTokenSource Budgeted(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static IDisposable Claim(string key)
    {
        foreach (var stale in Claims.Where(c => DateTime.UtcNow - c.Value > Budget).Select(c => c.Key).ToList())
            Claims.TryRemove(stale, out _);
        if (!Claims.TryAdd(key, DateTime.UtcNow))
            throw new BillingException(409, "The same request is already in progress.");
        return new Release(key);
    }

    private sealed class Release(string key) : IDisposable
    {
        public void Dispose() => Claims.TryRemove(key, out _);
    }

    private static string? Describe(ErrorListResponse1? e) => e == null ? null : string.Join("; ", e.Errors);

    private static string? DescribeMap(ErrorArrayMapResponse1? m) =>
        m?.Errors == null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private BillingException Translate(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        var reason = string.IsNullOrWhiteSpace(detail) ? $"Maxio refused the request (HTTP {status})." : detail!;
        _logger.LogWarning("Maxio {Method} answered {Status}: {Reason}", ex.Method, status, reason);
        return status switch
        {
            404 => new BillingException(404, "Not found: " + reason, ex),
            401 or 403 => new BillingException(502, "Billing system is unavailable.", ex),
            429 => new BillingException(503, "Billing system is busy, try again shortly.", ex),
            409 => new BillingException(409, reason, ex),
            >= 400 and < 500 => new BillingException(422, reason, ex),
            _ => new BillingException(502, "Billing system error.", ex),
        };
    }

    /// <summary>Runs a Maxio call (Case A typed error). settle re-reads Maxio when the connection fails mid-write.</summary>
    private async Task<T> CallA<T, TError>(Func<Task<T>> call, Func<TError, string?> describe, Func<Task<T?>>? settle = null)
        where T : class where TError : ApiError
    {
        try { return await call(); }
        catch (ApiException<TError> ex) { throw Translate(ex, describe(ex.Error)); }
        catch (Exception ex) when (ex is not BillingException) { return await Common(ex, settle); }
    }

    private async Task<T> CallB<T>(Func<Task<T>> call, Func<Task<T?>>? settle = null) where T : class
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) { throw Translate(ex, null); }
        catch (Exception ex) when (ex is not BillingException) { return await Common(ex, settle); }
    }

    private async Task<T> Common<T>(Exception ex, Func<Task<T?>>? settle) where T : class
    {
        switch (ex)
        {
            case OperationCanceledException:
                throw ex;
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio response could not be read");
                throw new BillingException(502, "Billing system returned an unreadable response.", rde);
            case SdkConnectionException conn: // includes SdkTimeoutException
                if (settle != null)
                {
                    T? settled;
                    try { settled = await settle(); }
                    catch (Exception)
                    {
                        throw new BillingException(504, "Billing system did not answer; the outcome is unknown.", conn);
                    }
                    if (settled != null) return settled;
                    throw new BillingException(504, "Billing system did not confirm the change; nothing was applied.", conn);
                }
                _logger.LogError(conn, "Maxio unreachable");
                throw new BillingException(504, "Billing system did not answer in time.", conn);
            case AuthSchemeException:
                throw new BillingException(502, "Billing system is unavailable.", ex);
            case ApiException api:
                throw Translate(api, null);
            default:
                throw ex;
        }
    }

    // ---------- plans ----------

    public async Task<(List<Product> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var batch = await CallB(() => _client.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: ct));
            if (batch.Count == 0) return (all, false);
            all.AddRange(batch.Where(x => x.Product != null).Select(x => x.Product));
        }
        return (all, true);
    }

    private static PlanDto ToDto(Product p) => new(p.Id, p.Handle, p.Name, p.Description,
        p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null, p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);

    public async Task<PlanListDto> GetPlansAsync(CancellationToken outer)
    {
        using var cts = Budgeted(outer);
        var (plans, truncated) = await ListPlansAsync(cts.Token);
        return new PlanListDto(plans.Select(ToDto).ToList(), truncated);
    }

    private async Task<Product> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "The plan handle is required.");
        var (plans, truncated) = await ListPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan == null)
        {
            if (truncated) throw new BillingException(503, "The plan catalog is too large to verify the plan.");
            throw new BillingException(404, $"'{handle}' is not a plan you can subscribe to.");
        }
        return plan;
    }

    // ---------- subscriptions ----------

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents == null) throw new BillingException(502, "Billing system did not report a balance for this subscription.");
        var balance = s.BalanceInCents.Value;
        return new SubscriptionDto(s.Id, s.State?.Value, s.Product?.Handle, s.Product?.Name, balance <= 0, balance,
            s.CurrentPeriodEndsAt, s.CanceledAt, s.NextAssessmentAt);
    }

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        var r = await CallB(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "Billing system returned no subscription.");
    }

    /// <summary>Reads the subscription and requires it to belong to the caller; otherwise 404.</summary>
    private async Task<Subscription> OwnedAsync(string callerName, int id, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadAsync(id, ct); }
        catch (BillingException e) when (e.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!string.Equals(sub.Customer?.Reference, ReferenceFor(callerName), StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<SubscriptionDto> Write(string claim, string callerName, int id, CancellationToken outer,
        Func<CancellationToken, Func<Task<SubscriptionResponse?>>, Task<SubscriptionResponse>> action, Func<Subscription, bool> reached)
    {
        using var cts = Budgeted(outer);
        var ct = cts.Token;
        using var _ = Claim(claim);
        await OwnedAsync(callerName, id, ct);
        var resp = await action(ct, async () =>
        {
            var s = await ReadAsync(id, ct);
            return reached(s) ? new SubscriptionResponse { Subscription = s } : null;
        });
        return await ToDtoSettled(resp.Subscription, id, ct);
    }

    /// <summary>A write response without a balance is completed by re-reading the subscription.</summary>
    private async Task<SubscriptionDto> ToDtoSettled(Subscription? sub, int id, CancellationToken ct)
    {
        if (sub == null || sub.BalanceInCents == null) sub = await ReadAsync(sub?.Id ?? id, ct);
        return ToDto(sub);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string callerName, int id, CancellationToken outer)
    {
        using var cts = Budgeted(outer);
        return ToDto(await OwnedAsync(callerName, id, cts.Token));
    }

    public async Task<SubscriptionDto> SubscribeAsync(string callerName, string? planHandle, CancellationToken outer)
    {
        using var cts = Budgeted(outer);
        var ct = cts.Token;
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var reference = ReferenceFor(callerName);
        using var _ = Claim($"subscribe:{reference}:{plan.Handle}");

        var customerId = await EnsureCustomerAsync(callerName, reference, ct);
        var site = await CallB(() => _client.Sites.ReadSite(cancellationToken: ct));
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var subRef = Guid.NewGuid().ToString();

        var created = await CallA<SubscriptionResponse, CreateSubscriptionError>(
            () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                        Reference = subRef,
                    }
                }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null,
            async () =>
            {
                try { return await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = subRef }, cancellationToken: ct); }
                catch (ApiException<FindSubscriptionError> f) when ((int)f.StatusCode == 404) { return null; }
            });
        if (created.Subscription?.Id is not int newId) throw new BillingException(502, "Billing system returned no subscription.");
        return await ToDtoSettled(created.Subscription, newId, ct);
    }

    private async Task<int> EnsureCustomerAsync(string callerName, string reference, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            if (found.Customer.Id.HasValue) return found.Customer.Id.Value;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { }
        catch (Exception ex) when (ex is ApiException or SdkException or OperationCanceledException) { await Common<CustomerResponse>(ex, null); }

        var user = await _users.FindByNameAsync(callerName);
        if (user == null || string.IsNullOrWhiteSpace(user.Email))
            throw new BillingException(401, "Your account has no email address on file.");
        var local = user.Email.Split('@')[0];
        var body = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { FirstName = local, LastName = local, Email = user.Email, Reference = reference }
            }
        };
        async Task<CustomerResponse?> Lookup()
        {
            try { return await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct); }
            catch (ApiException<RawError> r) when ((int)r.StatusCode == 404) { return null; }
        }
        CustomerResponse made;
        try
        {
            made = await CallA<CustomerResponse, CreateCustomerError>(
                () => _client.Customers.CreateCustomer(body, cancellationToken: ct),
                e => e.TryGetCustomerErrorResponse1(out _) ? "The billing customer could not be created." : null,
                Lookup);
        }
        catch (BillingException e) when (e.StatusCode == 422)
        {
            // Another request may have created the same customer first: use that one.
            var existing = await Lookup();
            if (existing == null) throw;
            made = existing;
        }
        return made.Customer.Id ?? throw new BillingException(502, "Billing system returned no customer id.");
    }

    public Task<SubscriptionDto> PauseAsync(string caller, int id, CancellationToken ct) =>
        Write($"pause:{id}", caller, id, ct,
            (t, settle) => CallA<SubscriptionResponse, PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null, settle),
            s => s.State == SubscriptionState.OnHold);

    public Task<SubscriptionDto> ResumeAsync(string caller, int id, CancellationToken ct) =>
        Write($"resume:{id}", caller, id, ct,
            (t, settle) => CallA<SubscriptionResponse, ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null, settle),
            s => s.State != SubscriptionState.OnHold);

    public Task<SubscriptionDto> CancelAsync(string caller, int id, CancellationToken ct) =>
        Write($"cancel:{id}", caller, id, ct,
            (t, settle) => CallA<SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                { SubscriptionId = id, Body = new CancellationRequest { Subscription = new CancellationOptions() } }, cancellationToken: t),
                e => e.TryGetCancelSubscriptionErrorResponse(out var c)
                    ? (c.TryGetErrorListResponse1(out var l) ? Describe(l) : null) : null, settle),
            s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> RestartAsync(string caller, int id, CancellationToken ct) =>
        Write($"restart:{id}", caller, id, ct,
            (t, settle) => CallA<SubscriptionResponse, ReactivateSubscriptionError>(
                () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                { SubscriptionId = id, Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = true } }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null, settle),
            s => s.State != SubscriptionState.Canceled);

    public async Task<SubscriptionDto> SwitchAsync(string caller, int id, string? planHandle, CancellationToken outer)
    {
        using var cts = Budgeted(outer);
        var ct = cts.Token;
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        using var _ = Claim($"switch:{id}");
        var current = await OwnedAsync(caller, id, ct);
        Func<Task<SubscriptionResponse?>> settle = async () =>
        {
            var s = await ReadAsync(id, ct);
            return s.Product?.Handle == plan.Handle ? new SubscriptionResponse { Subscription = s } : null;
        };
        Task<SubscriptionResponse> Update() => CallA<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null, settle);

        SubscriptionResponse resp;
        if (current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing)
        {
            try
            {
                resp = await CallA<SubscriptionResponse, MigrateSubscriptionProductError>(
                    () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true } }
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null, settle);
            }
            catch (BillingException e) when (e.StatusCode == 422 && e.Message.Contains("prorat", StringComparison.OrdinalIgnoreCase))
            {
                // Not eligible for a prorated migration: change the product directly.
                resp = await Update();
            }
        }
        else
        {
            resp = await Update();
        }
        return await ToDtoSettled(resp.Subscription, id, ct);
    }

    // ---------- usage ----------

    public async Task<UsageDayDto> GetUsageAsync(string caller, int id, DateOnly day, CancellationToken outer)
    {
        using var cts = Budgeted(outer);
        var ct = cts.Token;
        await OwnedAsync(caller, id, ct);
        var comps = await CallB(() => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var dayStart = day.ToDateTime(TimeOnly.MinValue);
        var result = new List<ComponentUsageDto>();
        var truncated = false;
        var metered = comps.Select(x => x.Component)
            .Where(x => x != null && x.Kind == ComponentKind.MeteredComponent && x.ComponentId.HasValue).ToList();
        foreach (var c in metered)
        {
            var componentId = c!.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            for (var page = 1; page <= MaxPages; page++)
            {
                var p = page;
                var batch = await CallB(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PageSize,
                }, cancellationToken: ct));
                if (batch.Count == 0) break;
                foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                {
                    if (u.CreatedAt?.Date != dayStart) continue;
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, QuantityOf(u.Quantity), u.Memo));
                }
                if (page == MaxPages) truncated = true;
            }
            result.Add(new ComponentUsageDto(c.ComponentId, c.ComponentHandle, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries));
        }
        return new UsageDayDto(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal QuantityOf(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------- staff: plans ----------

    public async Task<NewPlanDto> AddPlanAsync(string? name, decimal? price, string? brand, CancellationToken outer)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "The plan name is required.");
        if (price == null || price < 0 || decimal.Round(price.Value, 2) != price.Value) throw new BillingException(400, "The price must be zero or more with at most two decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "The brand is required.");
        var brands = await _brands.ListAsync();
        var match = brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase)
            || b.Id.ToString(CultureInfo.InvariantCulture) == brand.Trim());
        if (match == null)
            throw new BillingException(400, $"'{brand}' is not a catalog brand. Brands: {string.Join(", ", brands.Select(b => b.Brand))}.");
        var brandName = match.Brand;
        var handle = Slug($"{brandName}-{name}");
        if (handle.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");

        using var cts = Budgeted(outer);
        var ct = cts.Token;
        using var _ = Claim($"plan:{brandName.ToLowerInvariant()}");

        var families = await CallB(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        var family = families.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && string.Equals(f.Name, brandName, StringComparison.OrdinalIgnoreCase));
        var familyId = family?.Id;
        if (familyId == null)
        {
            var made = await CallA<ProductFamilyResponse, CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                { Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName } } }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null,
                async () =>
                {
                    var again = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
                    return again.Select(x => new ProductFamilyResponse { ProductFamily = x.ProductFamily })
                        .FirstOrDefault(x => x.ProductFamily != null && string.Equals(x.ProductFamily.Name, brandName, StringComparison.OrdinalIgnoreCase));
                });
            familyId = made.ProductFamily?.Id ?? throw new BillingException(502, "Billing system returned no product family.");
        }

        var cents = (long)decimal.Round(price.Value * 100m);
        ProductResponse product;
        try
        {
            product = await CallA<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null,
                async () =>
                {
                    try { return await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct); }
                    catch (ApiException<RawError> r) when ((int)r.StatusCode == 404) { return null; }
                });
        }
        catch (BillingException e) when (e.StatusCode == 422 && e.Message.Contains("handle", StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(409, "A plan with that name already exists for this brand.", e);
        }
        return new NewPlanDto(product.Product.Id, product.Product.Handle, product.Product.Name, price.Value, brandName);
    }

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    public async Task<IReadOnlyList<CurrencyPriceDto>> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken outer)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new BillingException(400, "The currency must be a three-letter code.");
        if (price == null || price <= 0) throw new BillingException(400, "The price must be greater than zero.");
        currency = currency.Trim().ToUpperInvariant();

        using var cts = Budgeted(outer);
        var ct = cts.Token;
        var (plans, truncated) = await ListPlansAsync(ct);
        if (!plans.Any(p => p.Id == planId))
            throw truncated ? new BillingException(503, "The plan catalog is too large to verify the plan.") : new BillingException(404, "Plan not found.");
        var site = await CallB(() => _client.Sites.ReadSite(cancellationToken: ct));
        var enabled = site.Site.NonPrimaryCurrencies ?? new List<string>();
        if (!enabled.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is not enabled on the billing site. Enabled: {(enabled.Count == 0 ? "none" : string.Join(", ", enabled))}.");

        using var _ = Claim($"currency:{planId}:{currency}");
        var prod = await CallB(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct));
        var pointId = prod.Product.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point.");
        ProductPricePoint? point = null;
        for (var page = 1; page <= 10 && point == null; page++)
        {
            var p = page;
            var list = await CallB(() => _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
            { ProductId = planId, CurrencyPrices = true, Page = p, PerPage = PageSize }, cancellationToken: ct));
            if (list.PricePoints.Count == 0) break;
            point = list.PricePoints.FirstOrDefault(x => x.Id == pointId);
        }
        if (point == null) throw new BillingException(503, "Could not find the plan's price point.");
        var existing = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

        // Unknown outcome: re-read the price point and accept the write only if the intended price is there.
        async Task<CurrencyPricesResponse?> SettleCurrency()
        {
            var list = await _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
            { ProductId = planId, CurrencyPrices = true, PerPage = PageSize }, cancellationToken: ct);
            var cp = list.PricePoints.FirstOrDefault(x => x.Id == pointId)?.CurrencyPrices?
                .Where(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && (decimal?)c.Price == price).ToList();
            return cp is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = cp } : null;
        }

        Task<CurrencyPricesResponse> Update(int currencyPriceId) => CallA<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
            () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price.Value }] }
            }, cancellationToken: ct),
            e => e.TryGetErrorArrayMapResponse1(out var m) ? DescribeMap(m) : null, SettleCurrency);

        CurrencyPricesResponse result;
        if (existing?.Id != null)
        {
            result = await Update(existing.Id.Value);
        }
        else
        {
            result = await CallA<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Round(price.Value), Role = CurrencyPriceRole.Baseline }]
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorArrayMapResponse1(out var m) ? DescribeMap(m) : null, SettleCurrency);
            var made = result.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (made?.Id != null && (decimal?)made.Price != price)
                result = await Update(made.Id.Value);
        }
        return result.CurrencyPrices.Select(c => new CurrencyPriceDto(c.Id, c.Currency, c.Price)).ToList();
    }

    // ---------- staff: next billing date ----------

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken outer)
    {
        using var cts = Budgeted(outer);
        var ct = cts.Token;
        using var _ = Claim($"billingdate:{id}");
        Subscription sub;
        try { sub = await ReadAsync(id, ct); }
        catch (BillingException e) when (e.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var when = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
        var resp = await CallA<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null,
            async () =>
            {
                var s = await ReadAsync(id, ct);
                return s.CurrentPeriodEndsAt is { } d && DateOnly.FromDateTime(d.Date) == date ? new SubscriptionResponse { Subscription = s } : null;
            });
        var updated = resp.Subscription ?? throw new BillingException(502, "Billing system returned no subscription.");
        if (updated.CurrentPeriodEndsAt is { } applied && DateOnly.FromDateTime(applied.Date) != date)
            throw new BillingException(409, "Billing system did not apply the date.");
        return await ToDtoSettled(updated, id, ct);
    }
}
