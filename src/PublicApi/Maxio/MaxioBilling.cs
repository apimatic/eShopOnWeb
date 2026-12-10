using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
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
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A refusal the endpoint turns into a 4xx/5xx answer with a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) { Status = status; }
}

/// <summary>
/// Claims taken before a Maxio write so a second caller doing the same thing is refused (409).
/// NOTE: held in process memory (the repo has no claim table); see maxio-advanced-billing-plan.md.
/// </summary>
public class WriteClaims
{
    private readonly ConcurrentDictionary<string, DateTime> _claims = new();

    public IDisposable Claim(string key)
    {
        if (!_claims.TryAdd(key, DateTime.UtcNow))
            throw new BillingException(409, "Another request doing the same thing is already in progress.");
        return new Release(this, key);
    }

    private sealed class Release(WriteClaims owner, string key) : IDisposable
    {
        public void Dispose() => owner._claims.TryRemove(key, out _);
    }
}

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, string Interval, int? BrandId, string? Brand);
public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt, bool? Paid);
public record UsageEventDto(long? Id, string Quantity, string? Memo, DateTimeOffset? CreatedAt);
public record UsageComponentDto(int ComponentId, string? Handle, string? Name, decimal Total, List<UsageEventDto> Events);
public record UsageDto(int SubscriptionId, string Date, List<UsageComponentDto> Components);

public class MaxioBilling
{
    public const string FAMILY_PREFIX = "eshop-brand-";
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 100;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(100);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly WriteClaims _claims;
    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioAdvancedBillingClient client, WriteClaims claims, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _claims = claims;
        _logger = logger;
    }

    // ---------------------------------------------------------------- error boundary

    /// <summary>Runs one feature under a single time budget and converts every SDK failure into a BillingException.</summary>
    public async Task<T> Run<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted, bool isWrite = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (ApiException ex)
        {
            var reason = Describe(ex);
            _logger.LogWarning("Maxio answered {Status}: {Reason}", (int)ex.StatusCode, reason);
            var status = (int)ex.StatusCode;
            if (ex is ResponseDeserializationException) throw new BillingException(502, "Maxio returned a response that could not be processed.", ex);
            if (status is 401 or 403 or 429 || status >= 500) throw new BillingException(502, "Billing system unavailable.", ex);
            if (status == 404) throw new BillingException(404, "Not found at the billing system. " + reason, ex);
            throw new BillingException(status is >= 400 and < 500 ? status : 502, reason, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timeout");
            throw new BillingException(502, isWrite ? "The billing system did not answer in time; the outcome is unknown." : "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, isWrite ? "The billing system was unreachable; the outcome is unknown." : "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing system credentials are not usable.", ex);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(502, "The billing system did not answer within the time budget.");
        }
    }

    private static string Describe(ApiException ex)
    {
        string? text = ex switch
        {
            ApiException<RawError> r => SafeRaw(r.Error),
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) && m.Errors is not null
                ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null,
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var c) ? c.ToString() : null,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text)
            ? $"The billing system refused the request (HTTP {(int)ex.StatusCode})."
            : "The billing system refused the request: " + text;
    }

    private static string? SafeRaw(RawError raw)
    {
        try { var s = raw.ReadAsString(); return s.Length > 500 ? s[..500] : s; } catch { return null; }
    }

    // ---------------------------------------------------------------- plans

    /// <summary>The set of plans this shop offers: non-archived products in a brand family.</summary>
    public async Task<List<(Product Product, int? BrandId)>> OfferedPlansAsync(CancellationToken ct)
    {
        var result = new List<(Product, int?)>();
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) throw new BillingException(502, "Too many plans to list completely.");
            var items = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: ct);
            foreach (var item in items)
            {
                var p = item.Product;
                var handle = p?.ProductFamily?.Handle;
                if (p is null || p.ArchivedAt is not null || handle is null || !handle.StartsWith(FAMILY_PREFIX, StringComparison.Ordinal)) continue;
                int? brandId = int.TryParse(handle[FAMILY_PREFIX.Length..], out var b) ? b : null;
                result.Add((p, brandId));
            }
            if (items.Count < PER_PAGE) break;
        }
        return result;
    }

    public static PlanDto ToDto(Product p, int? brandId) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.PriceInCents ?? 0,
            $"{p.Interval} {p.IntervalUnit}", brandId, p.ProductFamily?.Name);

    public async Task<List<PlanDto>> ListPlans(CancellationToken ct) =>
        (await OfferedPlansAsync(ct)).Select(x => ToDto(x.Product, x.BrandId)).ToList();

    private async Task<Product> RequireOfferedAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var plan = (await OfferedPlansAsync(ct)).FirstOrDefault(x => string.Equals(x.Product.Handle, handle, StringComparison.Ordinal));
        if (plan.Product is null) throw new BillingException(404, $"'{handle}' is not a plan this shop offers.");
        return plan.Product;
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string username, string? email, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedAsync(planHandle, ct);
        using var claim = _claims.Claim($"subscribe:{username}");

        var customerId = await EnsureCustomerAsync(username, email, ct);
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        // No card details: relationship-invoicing sites take remittance, statement sites take invoice.
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var reference = Guid.NewGuid().ToString();
        Subscription? created;
        try
        {
            created = (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                        Reference = reference,
                    },
                },
            }, cancellationToken: ct)).Subscription;
        }
        catch (SdkConnectionException)
        {
            // unknown outcome: look the write up by the reference we sent
            try
            {
                created = (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription;
            }
            catch (ApiException<RawError> nf) when ((int)nf.StatusCode == 404) { created = null; }
            if (created is null) throw new BillingException(502, "The billing system was unreachable; the outcome is unknown.");
        }
        if (created?.Id is null) throw new BillingException(502, "Maxio did not return the new subscription.");
        return ToSub(created, null);
    }

    private async Task<int> EnsureCustomerAsync(string username, string? email, CancellationToken ct)
    {
        var existing = await ReadCustomerAsync(username, ct);
        if (existing?.Id is int id) return id;

        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(422, "Your account has no email address, which billing requires.");
        try
        {
            var c = (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = username, LastName = "Shopper", Email = email, Reference = username },
                },
            }, cancellationToken: ct)).Customer;
            return c?.Id ?? throw new BillingException(502, "Maxio did not return the new customer.");
        }
        catch (SdkConnectionException)
        {
            var again = await ReadCustomerAsync(username, ct);
            if (again?.Id is int id2) return id2;
            throw new BillingException(502, "The billing system was unreachable; the outcome is unknown.");
        }
    }

    private async Task<Customer?> ReadCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
    }

    // ---------------------------------------------------------------- reads

    private static SubscriptionDto ToSub(Subscription s, bool? paid) =>
        new(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.CurrentPeriodEndsAt, s.NextAssessmentAt, paid);

    /// <summary>Reads a subscription and requires it to belong to <paramref name="username"/> (otherwise 404).</summary>
    private async Task<Subscription> OwnedAsync(string username, int id, CancellationToken ct)
    {
        Subscription? s;
        try { s = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription; }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { s = null; }
        if (s is null || !string.Equals(s.Customer?.Reference, username, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    public async Task<SubscriptionDto> GetAsync(string username, int id, CancellationToken ct)
    {
        var s = await OwnedAsync(username, id, ct);
        var openDue = false;
        var any = false;
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) throw new BillingException(502, "Too many invoices to evaluate.");
            var invoices = (await _client.Invoices.ListInvoices(new ListInvoicesRequest { SubscriptionId = id, Status = InvoiceStatus.Open, Page = page, PerPage = PER_PAGE }, cancellationToken: ct)).Invoices;
            any = true;
            foreach (var inv in invoices ?? [])
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) openDue = true;
            if (invoices is null || invoices.Count < PER_PAGE) break;
        }
        if (s.BalanceInCents is null && !any) throw new BillingException(502, "Could not determine the balance.");
        var paid = (s.BalanceInCents ?? 0) <= 0 && !openDue;
        return ToSub(s, paid);
    }

    // ---------------------------------------------------------------- state changes

    private async Task<Subscription> Settle(int id, Func<Subscription, bool> reached, CancellationToken ct)
    {
        try
        {
            var s = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
            if (s is not null && reached(s)) return s;
        }
        catch (SdkException) { }
        throw new BillingException(502, "The billing system was unreachable; the outcome is unknown.");
    }

    public async Task<SubscriptionDto> PauseAsync(string username, int id, CancellationToken ct)
    {
        var s = await OwnedAsync(username, id, ct);
        if (s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Paused) throw new BillingException(409, "The subscription is already paused.");
        if (s.State == SubscriptionState.Canceled) throw new BillingException(409, "A cancelled subscription cannot be paused.");
        using var claim = _claims.Claim($"sub:{id}");
        Subscription? r;
        try { r = (await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription; }
        catch (SdkConnectionException) { r = await Settle(id, x => x.State == SubscriptionState.OnHold, ct); }
        return ToSub(r ?? s, null);
    }

    public async Task<SubscriptionDto> ResumeAsync(string username, int id, CancellationToken ct)
    {
        var s = await OwnedAsync(username, id, ct);
        if (s.State != SubscriptionState.OnHold && s.State != SubscriptionState.Paused) throw new BillingException(409, "Only a paused subscription can be resumed.");
        using var claim = _claims.Claim($"sub:{id}");
        Subscription? r;
        try { r = (await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription; }
        catch (SdkConnectionException) { r = await Settle(id, x => x.State != SubscriptionState.OnHold, ct); }
        return ToSub(r ?? s, null);
    }

    public async Task<SubscriptionDto> CancelAsync(string username, int id, CancellationToken ct)
    {
        var s = await OwnedAsync(username, id, ct);
        if (s.State == SubscriptionState.Canceled) throw new BillingException(409, "The subscription is already cancelled.");
        using var claim = _claims.Claim($"sub:{id}");
        Subscription? r;
        try { r = (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, ct)).Subscription; }
        catch (SdkConnectionException) { r = await Settle(id, x => x.State == SubscriptionState.Canceled, ct); }
        return ToSub(r ?? s, null);
    }

    public async Task<SubscriptionDto> RestartAsync(string username, int id, CancellationToken ct)
    {
        var s = await OwnedAsync(username, id, ct);
        if (s.State != SubscriptionState.Canceled) throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        using var claim = _claims.Claim($"sub:{id}");
        Subscription? r;
        try { r = (await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, NoRetry, ct)).Subscription; }
        catch (SdkConnectionException) { r = await Settle(id, x => x.State != SubscriptionState.Canceled, ct); }
        return ToSub(r ?? s, null);
    }

    public async Task<SubscriptionDto> SwitchAsync(string username, int id, string? newPlanHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedAsync(newPlanHandle, ct);
        var s = await OwnedAsync(username, id, ct);
        if (string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");
        using var claim = _claims.Claim($"sub:{id}");

        try
        {
            if (s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing)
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
                // Migration is refused for cancelled / on-hold / past-due subscriptions; an immediate product update is not.
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                }, NoRetry, ct);
            }
        }
        catch (SdkConnectionException) { /* settled by the read-back below */ }

        var after = await Settle(id, x => x.Product?.Handle == plan.Handle, ct);
        return ToSub(after, null);
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDto> UsageAsync(string username, int id, DateOnly day, CancellationToken ct)
    {
        await OwnedAsync(username, id, ct);
        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);
        var dto = new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), []);
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(-1);
        var until = since.AddDays(3);

        foreach (var sc in components.Select(c => c.Component).Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent))
        {
            var events = new List<UsageEventDto>();
            decimal total = 0;
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) throw new BillingException(502, "Too much usage to evaluate completely.");
                var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = sc!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PER_PAGE,
                }, cancellationToken: ct);
                foreach (var u in usages.Select(x => x.Usage).Where(x => x is not null))
                {
                    // the row's own offset is the site's offset
                    if (u!.CreatedAt is not { } at || DateOnly.FromDateTime(at.DateTime) != day) continue;
                    string q; decimal qd;
                    if (u.Quantity is { } quantity && quantity.TryGetInt(out var qi)) { q = qi.ToString(CultureInfo.InvariantCulture); qd = qi; }
                    else if (u.Quantity is { } q2 && q2.TryGetString(out var qs) && decimal.TryParse(qs, NumberStyles.Number, CultureInfo.InvariantCulture, out qd)) q = qs;
                    else throw new BillingException(502, "A usage record had a quantity that could not be read.");
                    total += qd;
                    events.Add(new UsageEventDto(u.Id, q, u.Memo, u.CreatedAt));
                }
                if (usages.Count < PER_PAGE) break;
            }
            dto.Components.Add(new UsageComponentDto(sc!.ComponentId!.Value, sc.ComponentHandle, sc.Name, total, events));
        }
        return dto;
    }

    // ---------------------------------------------------------------- staff: plans

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, int brandId, string? brandName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (brandName is null) throw new BillingException(404, $"Brand {brandId} is not in the shop's catalog.");
        if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
            throw new BillingException(400, "The monthly price must be positive with at most two decimals.");
        var cents = checked((long)(monthlyPrice * 100));
        var handle = $"{Slug(name)}-{brandId}";

        using var planClaim = _claims.Claim($"plan:{handle}");
        var family = await EnsureFamilyAsync(brandId, brandName, ct);
        Product? product;
        try
        {
            product = (await _client.Products.CreateProduct(new CreateProductRequest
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
                        RequireCreditCard = false,
                    },
                },
            }, cancellationToken: ct)).Product;
        }
        catch (SdkConnectionException)
        {
            try { product = (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product; }
            catch (ApiException) { product = null; }
            if (product is null) throw new BillingException(502, "The billing system was unreachable; the outcome is unknown.");
        }
        if (product is null) throw new BillingException(502, "Maxio did not return the new plan.");
        return ToDto(product, brandId);
    }

    private async Task<ProductFamily> EnsureFamilyAsync(int brandId, string brandName, CancellationToken ct)
    {
        var handle = FAMILY_PREFIX + brandId.ToString(CultureInfo.InvariantCulture);
        ProductFamily? Find(IReadOnlyList<ProductFamilyResponse> list) => list.Select(x => x.ProductFamily).FirstOrDefault(f => f?.Handle == handle);

        var found = Find(await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        if (found is not null) return found;
        using var familyClaim = _claims.Claim($"family:{brandId}");
        var created = await CreateFamilyAsync(handle, brandName, ct);
        return created;
    }

    private async Task<ProductFamily> CreateFamilyAsync(string handle, string brandName, CancellationToken ct)
    {
        try
        {
            var f = (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } },
            }, cancellationToken: ct)).ProductFamily;
            return f ?? throw new BillingException(502, "Maxio did not return the new product family.");
        }
        catch (SdkConnectionException)
        {
            var list = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
            var f = list.Select(x => x.ProductFamily).FirstOrDefault(x => x?.Handle == handle);
            return f ?? throw new BillingException(502, "The billing system was unreachable; the outcome is unknown.");
        }
    }


    // ---------------------------------------------------------------- staff: currency price

    public async Task<object> AddCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "A currency is required.");
        if (price <= 0) throw new BillingException(400, "The price must be positive.");
        var plan = (await OfferedPlansAsync(ct)).FirstOrDefault(x => x.Product.Id == planId).Product
                   ?? throw new BillingException(404, $"Plan {planId} is not a plan this shop offers.");

        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        var allowed = site.NonPrimaryCurrencies ?? [];
        var code = currency.Trim().ToUpperInvariant();
        if (!allowed.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"'{code}' is not enabled on the billing site. Allowed: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}.");

        var pricePointId = plan.DefaultProductPricePointId
                           ?? throw new BillingException(422, "The plan has no default price point.");
        // Maxio takes whole currency units here (int); fractional prices are refused rather than rounded.
        if (decimal.Round(price) != price) throw new BillingException(400, "The price must be a whole number of currency units.");

        using var claim = _claims.Claim($"currency:{pricePointId}:{code}");
        var created = await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
        {
            ProductPricePointId = pricePointId,
            Body = new CreateProductCurrencyPricesRequest
            {
                CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = checked((int)price), Role = CurrencyPriceRole.Baseline }],
            },
        }, cancellationToken: ct);
        return new
        {
            planId,
            pricePointId,
            currencyPrices = created.CurrencyPrices.Select(c => new { c.Currency, c.Price, c.FormattedPrice }),
        };
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct)
    {
        Subscription? s;
        try { s = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription; }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { s = null; }
        if (s is null) throw new BillingException(404, "Subscription not found.");

        var offset = (s.CurrentPeriodEndsAt ?? s.NextAssessmentAt)?.Offset
                     ?? throw new BillingException(502, "Cannot tell the billing site's time zone for this subscription.");
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);

        using var claim = _claims.Claim($"sub:{id}");
        try
        {
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, NoRetry, ct);
        }
        catch (SdkConnectionException) { /* settled by the read-back below */ }

        var after = await Settle(id, x => Dates(x).Any(d => d == date), ct);
        return ToSub(after, null);
    }

    private static IEnumerable<DateOnly> Dates(Subscription s)
    {
        if (s.CurrentPeriodEndsAt is { } a) yield return DateOnly.FromDateTime(a.DateTime);
        if (s.NextAssessmentAt is { } b) yield return DateOnly.FromDateTime(b.DateTime);
    }
}
