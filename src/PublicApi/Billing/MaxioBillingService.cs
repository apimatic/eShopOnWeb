using System;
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
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An error the app answers with a 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message) : base(message) { Status = status; }
}

public record PlanDto(int PlanId, string Name, string Handle, int BrandId, string? Brand, decimal MonthlyPrice, string Currency);

public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string State, bool Paid, long? BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);
public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity, bool Truncated, List<UsageEntryDto> Entries);
public record UsageDayDto(int SubscriptionId, string Date, List<ComponentUsageDto> Components);

/// <summary>
/// All calls to Maxio (the billing system of record) go through here. Maxio failures are translated to <see cref="BillingException"/>.
/// </summary>
public class MaxioBillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private const string CUSTOMER_REF_PREFIX = "eshop:";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IRepository<Plan> _plans;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IRepository<Plan> plans, IRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _plans = plans;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    public static string CustomerReference(string userName) => CUSTOMER_REF_PREFIX + userName.Trim().ToLowerInvariant();

    // ------------------------------------------------------------------ error translation

    private static string? Errors(ErrorListResponse1 l) => string.Join("; ", l.Errors);

    private static string? MapErrors(ErrorArrayMapResponse1 m) =>
        string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private static string Trim(string? s) => string.IsNullOrWhiteSpace(s) ? "" : (s.Length > 300 ? s[..300] : s);

    private static BillingException Map(int status, string? reason)
    {
        var detail = string.IsNullOrWhiteSpace(reason) ? "" : ": " + Trim(reason);
        return status switch
        {
            404 => new BillingException(404, "Not found in the billing system" + detail),
            409 => new BillingException(409, "The billing system refused the request (conflict)" + detail),
            400 or 422 => new BillingException(422, "The billing system refused the request" + detail),
            401 or 403 => new BillingException(502, "The billing system rejected this application's credentials."),
            429 => new BillingException(503, "The billing system is rate limiting; try again shortly."),
            _ => new BillingException(502, "The billing system failed to process the request (HTTP " + status + ")."),
        };
    }

    private async Task<T> Run<T, TError>(Func<CancellationToken, Task<T>> call, Func<TError, string?>? describe, CancellationToken ct)
        where TError : class
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TError> ex)
        {
            string? reason = null;
            if (ex.Error is RawError r0) reason = SafeRaw(r0);
            else if (describe != null) reason = describe(ex.Error);
            _logger.LogWarning("Maxio answered {Status}: {Reason}", (int)ex.StatusCode, Trim(reason));
            throw Map((int)ex.StatusCode, reason);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning(ex, "Maxio response could not be read (status {Status})", (int)ex.StatusCode);
            throw Map((int)ex.StatusCode >= 400 ? (int)ex.StatusCode : 502, null);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new BillingException(504, "The billing system did not answer in time; the outcome of this request is unknown, check the subscription before retrying.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system is unreachable; the outcome of this request is unknown, check the subscription before retrying.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing");
            throw new BillingException(502, "The billing system credentials are not usable.");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time; the outcome of this request is unknown, check the subscription before retrying.");
        }
    }

    private static string? SafeRaw(RawError raw)
    {
        try { return raw.ReadAsString(); } catch { return null; }
    }

    // ------------------------------------------------------------------ plans (app side)

    public async Task<List<PlanDto>> ListPlansAsync()
    {
        var plans = (await _plans.ListAsync()).Where(p => p.Active).OrderBy(p => p.Id).ToList();
        var brands = (await _brands.ListAsync()).ToDictionary(b => b.Id, b => b.Brand);
        return plans.Select(p => ToDto(p, brands)).ToList();
    }

    private static PlanDto ToDto(Plan p, IDictionary<int, string> brands) =>
        new(p.Id, p.Name, p.Handle, p.CatalogBrandId, brands.TryGetValue(p.CatalogBrandId, out var b) ? b : null,
            p.PriceInCents / 100m, p.Currency);

    private async Task<Plan> OfferedPlanAsync(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var h = handle.Trim();
        var plan = (await _plans.ListAsync()).FirstOrDefault(p => p.Active && string.Equals(p.Handle, h, StringComparison.OrdinalIgnoreCase));
        if (plan == null)
            throw new BillingException(422, $"'{h}' is not a plan offered by this shop.");
        return plan;
    }

    // ------------------------------------------------------------------ subscriptions

    private async Task<Site> ReadSiteAsync(CancellationToken ct)
    {
        var r = await Run<SiteResponse, RawError>(c => _client.Sites.ReadSite(cancellationToken: c), null, ct);
        return r.Site ?? throw new BillingException(502, "The billing system returned no site information.");
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var reference = CustomerReference(userName);
        var existing = await FindCustomerAsync(reference, ct);
        if (existing != null) return existing.Value;

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(422, "Your account has no e-mail address, which billing requires.");
        var first = email.Split('@')[0];
        try
        {
            var created = await Run<CustomerResponse, CreateCustomerError>(c => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference }
                    }
                }, cancellationToken: c), null, ct);
            return created.Customer.Id ?? throw new BillingException(502, "The billing system returned no customer id.");
        }
        catch (BillingException)
        {
            // Another request may have created the same customer in between: read it back before failing.
            var again = await FindCustomerAsync(reference, ct);
            if (again != null) return again.Value;
            throw;
        }
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var c = await Run<CustomerResponse, RawError>(x => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: x), null, ct);
            return c.Customer?.Id;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        var plan = await OfferedPlanAsync(planHandle);
        var site = await ReadSiteAsync(ct);
        var customerId = await EnsureCustomerAsync(userName, ct);

        // No card on file: bill by invoice. Relationship Invoicing sites call it "remittance", statement sites "invoice".
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var created = await Run<SubscriptionResponse, CreateSubscriptionError>(c => _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                    }
                }
            }, cancellationToken: c), e => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null, ct);
        var id = created.Subscription?.Id ?? throw new BillingException(502, "The billing system returned no subscription id.");
        _logger.LogInformation("Subscribed {User} to plan {Plan} as Maxio subscription {Id}", userName, plan.Handle, id);
        return await GetOwnedAsync(userName, id, ct);
    }

    private async Task<Subscription> ReadOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        Subscription? s;
        try
        {
            var r = await Run<SubscriptionResponse, RawError>(c => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c), null, ct);
            s = r.Subscription;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (s == null || !string.Equals(s.Customer?.Reference, CustomerReference(userName), StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private static string State(Subscription s) => s.State?.Value ?? "unknown";

    private static SubscriptionDto ToDto(Subscription s) =>
        new(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, State(s), s.BalanceInCents is { } b && b <= 0, s.BalanceInCents,
            s.CurrentPeriodEndsAt, s.NextAssessmentAt);

    public async Task<SubscriptionDto> GetOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
        => ToDto(await ReadOwnedAsync(userName, subscriptionId, ct));

    public async Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct)
    {
        var s = await ReadOwnedAsync(userName, id, ct);
        if (s.State == SubscriptionState.OnHold) return ToDto(s);
        if (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired)
            throw new BillingException(409, $"A subscription that is {State(s)} cannot be paused.");
        await Run<SubscriptionResponse, PauseSubscriptionError>(c => _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            e => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null, ct);
        return await GetOwnedAsync(userName, id, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct)
    {
        var s = await ReadOwnedAsync(userName, id, ct);
        if (s.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"Only a paused subscription can be resumed; this one is {State(s)}.");
        await Run<SubscriptionResponse, ResumeSubscriptionError>(c => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            e => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null, ct);
        return await GetOwnedAsync(userName, id, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct)
    {
        var s = await ReadOwnedAsync(userName, id, ct);
        if (s.State == SubscriptionState.Canceled) return ToDto(s);
        await Run<SubscriptionResponse, CancelSubscriptionError>(c => _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), null, ct);
        return await GetOwnedAsync(userName, id, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct)
    {
        var s = await ReadOwnedAsync(userName, id, ct);
        if (s.State != SubscriptionState.Canceled)
            throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is {State(s)}.");
        await ReactivateAsync(id, ct);
        return await GetOwnedAsync(userName, id, ct);
    }

    private Task<SubscriptionResponse> ReactivateAsync(int id, CancellationToken ct) =>
        Run<SubscriptionResponse, ReactivateSubscriptionError>(c => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true) }
            }, cancellationToken: c), e => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null, ct);

    public async Task<SubscriptionDto> SwitchAsync(string userName, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await OfferedPlanAsync(planHandle);
        var s = await ReadOwnedAsync(userName, id, ct);

        if (!string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
        {
            await Run<SubscriptionResponse, UpdateSubscriptionError>(c => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                }, cancellationToken: c), e => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null, ct);
        }

        // Switching puts the shopper on the new plan: a cancelled subscription is brought back to life on it.
        if (s.State == SubscriptionState.Canceled)
            await ReactivateAsync(id, ct);

        var after = await ReadOwnedAsync(userName, id, ct);
        if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(502, "The billing system did not move the subscription to the requested plan.");
        return ToDto(after);
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageDayDto> UsageForDayAsync(string userName, int id, DateOnly day, CancellationToken ct)
    {
        await ReadOwnedAsync(userName, id, ct);

        var comps = await Run<IReadOnlyList<SubscriptionComponentResponse>, RawError>(c => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c), null, ct);
        var metered = comps.Select(x => x.Component)
            .Where(x => x != null && x.Kind == ComponentKind.MeteredComponent && x.ArchivedAt == null && x.ComponentId != null)
            .ToList();

        var result = new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), new List<ComponentUsageDto>());
        // Maxio reads the dates in the site's time zone: ask for a wider window, then keep the entries created on the chosen day.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        const int perPage = 200, maxPages = 25;

        foreach (var comp in metered)
        {
            var componentId = comp!.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            bool truncated = false;
            for (int page = 1; ; page++)
            {
                var pageNo = page;
                var batch = await Run<IReadOnlyList<UsageResponse>, RawError>(c => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = pageNo,
                        PerPage = perPage
                    }, cancellationToken: c), null, ct);
                foreach (var u in batch.Select(b => b.Usage).Where(b => b != null))
                {
                    if (u!.CreatedAt is { } created && DateOnly.FromDateTime(created.DateTime) == day)
                        entries.Add(new UsageEntryDto(u.Id, created, QuantityOf(u.Quantity), u.Memo));
                }
                if (batch.Count < perPage) break;
                if (page >= maxPages) { truncated = true; break; }
            }
            result.Components.Add(new ComponentUsageDto(componentId, comp.Name, comp.UnitName, entries.Sum(e => e.Quantity), truncated, entries));
        }
        return result;
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ staff: plans

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice == null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value)
            throw new BillingException(400, "monthlyPrice is required, must not be negative and has at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required (a catalog brand id or name).");

        var brands = await _brands.ListAsync();
        var b = int.TryParse(brand, out var brandId)
            ? brands.FirstOrDefault(x => x.Id == brandId)
            : brands.FirstOrDefault(x => string.Equals(x.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (b == null)
            throw new BillingException(422, $"'{brand}' is not a brand in the shop's catalog.");

        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        if ((await _plans.ListAsync()).Any(p => p.Handle == handle))
            throw new BillingException(409, $"A plan with handle '{handle}' already exists.");

        var site = await ReadSiteAsync(ct);
        var familyId = await ResolveFamilyAsync(ct);
        var cents = (long)decimal.Round(monthlyPrice.Value * 100m);

        var created = await Run<ProductResponse, CreateProductError>(c => _client.Products.CreateProduct(
            new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Handle = handle,
                        Description = $"{name.Trim()} ({b.Brand})",
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                    }
                }
            }, cancellationToken: c), e => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null, ct);
        var product = created.Product ?? throw new BillingException(502, "The billing system returned no product.");
        if (product.Id == null || product.DefaultProductPricePointId == null)
            throw new BillingException(502, "The billing system returned no product id / price point.");

        var plan = new Plan(name.Trim(), handle, b.Id, cents, site.Currency ?? "USD", product.Id.Value, product.DefaultProductPricePointId.Value);
        plan = await _plans.AddAsync(plan);
        return ToDto(plan, brands.ToDictionary(x => x.Id, x => x.Brand));
    }

    private const string PLAN_FAMILY_HANDLE = "eshop-plans";

    /// <summary>All shop plans live in one dedicated product family (found by handle, created on first use), so a subscriber can switch between any two plans and keep the family's components.</summary>
    private async Task<int> ResolveFamilyAsync(CancellationToken ct)
    {
        for (int page = 1; page <= 20; page++)
        {
            var p = page;
            var fams = await Run<IReadOnlyList<ProductFamilyResponse>, RawError>(c => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: c), null, ct);
            var hit = fams.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Id != null && string.Equals(f.Handle, PLAN_FAMILY_HANDLE, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit.Id!.Value;
            break; // the list call is not paged
        }

        try
        {
            var made = await Run<ProductFamilyResponse, CreateProductFamilyError>(c => _client.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = "eShop plans", Handle = PLAN_FAMILY_HANDLE } }
                }, cancellationToken: c), e => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null, ct);
            return made.ProductFamily?.Id ?? throw new BillingException(502, "The billing system returned no product family.");
        }
        catch (BillingException)
        {
            // created by a concurrent request in between: read it back
            var fams = await Run<IReadOnlyList<ProductFamilyResponse>, RawError>(c => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: c), null, ct);
            var hit = fams.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Id != null && string.Equals(f.Handle, PLAN_FAMILY_HANDLE, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit.Id!.Value;
            throw;
        }
    }

    private Task<ProductPricePointResponse> ReadPricePointAsync(Plan plan, CancellationToken ct) =>
        Run<ProductPricePointResponse, RawError>(c => _client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest { ProductId = plan.MaxioProductId, PricePointId = plan.MaxioPricePointId, CurrencyPrices = true },
            cancellationToken: c), null, ct);

    public async Task<object> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        var plan = await _plans.GetByIdAsync(planId) ?? throw new BillingException(404, "Plan not found.");
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
            throw new BillingException(400, "currency must be a 3 letter ISO code.");
        if (price == null || price < 0) throw new BillingException(400, "price is required and must not be negative.");
        var code = currency.Trim().ToUpperInvariant();

        var site = await ReadSiteAsync(ct);
        if (string.Equals(code, site.Currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the plan's own currency; its price is the plan's monthly price.");

        var pp = await ReadPricePointAsync(plan, ct);
        var existing = pp.PricePoint?.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, code, StringComparison.OrdinalIgnoreCase));

        if (existing?.Id == null)
        {
            // Create takes a whole-unit price; a fractional part is put on with an update.
            var whole = (int)decimal.Truncate(price.Value);
            await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(c => _client.ProductPricePoints.CreateProductCurrencyPrices(
                new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = plan.MaxioPricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = whole, Role = CurrencyPriceRole.Baseline }]
                    }
                }, cancellationToken: c), e => e.TryGetErrorArrayMapResponse1(out var m) ? MapErrors(m) : null, ct);
            if (whole == price.Value) return await ReadCurrencyPriceAsync(plan, code, ct);

            pp = await ReadPricePointAsync(plan, ct);
            existing = pp.PricePoint?.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, code, StringComparison.OrdinalIgnoreCase));
        }
        if (existing?.Id == null) throw new BillingException(502, "The billing system did not return the new currency price.");

        await Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(c => _client.ProductPricePoints.UpdateProductCurrencyPrices(
            new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = plan.MaxioPricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price.Value }] }
            }, cancellationToken: c), e => e.TryGetErrorArrayMapResponse1(out var m) ? MapErrors(m) : null, ct);
        return await ReadCurrencyPriceAsync(plan, code, ct);
    }

    private async Task<object> ReadCurrencyPriceAsync(Plan plan, string code, CancellationToken ct)
    {
        var pp = await ReadPricePointAsync(plan, ct);
        var cp = pp.PricePoint?.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, code, StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(502, "The billing system did not return the currency price.");
        return new { planId = plan.Id, currency = cp.Currency, price = cp.Price, formattedPrice = cp.FormattedPrice };
    }

    // ------------------------------------------------------------------ staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date formatted YYYY-MM-DD.");

        Subscription? s;
        try
        {
            s = (await Run<SubscriptionResponse, RawError>(c => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), null, ct)).Subscription;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (s == null) throw new BillingException(404, "Subscription not found.");
        if (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.AwaitingSignup)
            throw new BillingException(409, $"A {State(s)} subscription is not billed, so it has no next billing date.");

        var offset = s.CurrentPeriodEndsAt?.Offset ?? s.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var when = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (when <= DateTimeOffset.UtcNow)
            throw new BillingException(422, "The next billing date must be in the future.");

        await Run<SubscriptionResponse, UpdateSubscriptionError>(c => _client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } }
            }, cancellationToken: c), e => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null, ct);

        var after = (await Run<SubscriptionResponse, RawError>(c => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), null, ct)).Subscription;
        return ToDto(after ?? s);
    }
}
