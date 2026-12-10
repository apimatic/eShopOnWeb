using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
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
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, long PriceInCents, int? Interval, string? IntervalUnit, string? Brand);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Complete);
public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, long? BalanceInCents, bool Paid, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);
public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Quantity);
public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Complete);
public record CurrencyPriceDto(int PlanId, int PricePointId, string Currency, decimal Price);
public record NextBillingDateDto(int SubscriptionId, string NextBillingDate, string? State);

/// <summary>
/// The only place the Maxio SDK is called. Every failure leaves as a <see cref="BillingException"/> with a 4xx/5xx status.
/// </summary>
public class BillingService
{
    private const int PAGE_SIZE = 200;
    private const int MAX_PLAN_PAGES = 50;
    private const int MAX_CUSTOMER_PAGES = 10;
    private const int MAX_USAGE_PAGES = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly ClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient maxio, ClaimStore claims, UserManager<ApplicationUser> users,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _claims = claims;
        _users = users;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- error boundary

    private static string MapErrors(IReadOnlyDictionary<string, System.Text.Json.JsonElement>? errors) =>
        errors is null ? "" : string.Join("; ", errors.Select(kv => $"{kv.Key}: {kv.Value.GetRawText()}"));

    private static string Join(IEnumerable<string>? errors) => errors is null ? "" : string.Join("; ", errors);

    /// <summary>Runs one request's Maxio work under a total budget.</summary>
    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing system did not answer in time.");
        }
    }

    /// <summary>Calls Maxio and maps failure: the typed reason is read with <paramref name="reason"/>.</summary>
    private async Task<T> Call<T, TError>(Func<Task<T>> call, Func<TError, string?>? reason = null) where TError : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            throw Map(ex.StatusCode, reason?.Invoke(ex.Error) ?? (ex.Error.TryGetRawError(out var raw) ? Raw(raw) : null), ex);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex);
        }
    }

    private async Task<T> CallRaw<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw Map(ex.StatusCode, Raw(ex.Error), ex);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex);
        }
    }

    private static string? Raw(RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            return s is { Length: > 300 } ? s[..300] : s;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private BillingException Map(HttpStatusCode status, string? reason, Exception ex)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio answered {Status}: {Reason}", code, reason);
        // our credentials / quota are not the caller's fault
        if (code is 401 or 403) return new BillingException(502, "Billing system is unavailable.", ex);
        if (code == 429) return new BillingException(503, "Billing system is busy. Try again shortly.", ex);
        var text = string.IsNullOrWhiteSpace(reason) ? $"Billing system refused the request (HTTP {code})." : $"Billing system: {reason}";
        if (code == 404) return new BillingException(404, text, ex);
        if (code is >= 400 and < 500) return new BillingException(code == 422 ? 422 : 400, text, ex);
        return new BillingException(502, "Billing system failed to process the request.", ex);
    }

    private BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rd:
                var s = (int)rd.StatusCode;
                _logger.LogError(rd, "Maxio answered with a body that could not be read (HTTP {Status})", s);
                return s is >= 400 and < 500 && s is not (401 or 403 or 429)
                    ? new BillingException(s == 404 ? 404 : 422, $"Billing system refused the request (HTTP {s}).", ex)
                    : new BillingException(502, "Billing system returned a response that could not be processed.", ex);
            case ApiException api:
                return Map(api.StatusCode, null, ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio timed out");
                return new BillingException(504, "Billing system did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new BillingException(502, "Billing system is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or rejected");
                return new BillingException(502, "Billing system is unavailable.", ex);
            default:
                throw ex;
        }
    }

    private static bool IsUnknownOutcome(Exception? ex) =>
        ex is SdkConnectionException || (ex is ResponseDeserializationException rd && (int)rd.StatusCode is >= 200 and < 300);

    private static bool Unknown(BillingException ex) => IsUnknownOutcome(ex.InnerException);

    // ---------------------------------------------------------------- plan catalog

    private async Task<(List<Product> Products, bool Complete)> ListAllProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PLAN_PAGES; page++)
        {
            var p = page;
            var rows = await CallRaw(() => _maxio.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = PAGE_SIZE }, cancellationToken: ct));
            all.AddRange(rows.Select(r => r.Product).OfType<Product>());
            if (rows.Count < PAGE_SIZE) return (all, true);
        }
        return (all, false);
    }

    private static PlanDto ToPlan(Product p) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, p.PriceInCents ?? 0, p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);

    private async Task<Product> RequirePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (products, complete) = await ListAllProducts(ct);
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (match != null) return match;
        if (!complete) throw new BillingException(503, "Plan catalog too large to verify the plan handle.");
        throw new BillingException(404, $"No plan with handle '{handle}' is available to subscribe to.");
    }

    public Task<PlanListDto> ListPlans(CancellationToken ct) => Bounded(async t =>
    {
        var (products, complete) = await ListAllProducts(t);
        return new PlanListDto(products.Select(ToPlan).ToList(), complete);
    }, ct);

    // ---------------------------------------------------------------- customers / ownership

    private sealed record Owners(List<Customer> Customers, bool Complete);

    private async Task<Owners> FindOwnerCustomers(string userName, CancellationToken ct)
    {
        var found = new Dictionary<int, Customer>();
        try
        {
            var byRef = await _maxio.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct);
            if (byRef.Customer is { Id: not null } c) found[c.Id.Value] = c;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }
        catch (Exception ex) when (ex is not BillingException) { throw Translate(ex); }

        var complete = true;
        var email = await EmailOf(userName);
        if (email != null)
        {
            complete = false;
            for (var page = 1; page <= MAX_CUSTOMER_PAGES; page++)
            {
                var p = page;
                var rows = await CallRaw(() => _maxio.Customers.ListCustomers(new ListCustomersRequest { Q = email, Page = p, PerPage = PAGE_SIZE }, cancellationToken: ct));
                foreach (var row in rows)
                    if (row.Customer is { Id: not null } c && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))
                        found[c.Id.Value] = c;
                if (rows.Count < PAGE_SIZE) { complete = true; break; }
            }
        }
        return new Owners(found.Values.ToList(), complete);
    }

    private async Task<string?> EmailOf(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email) && userName.Contains('@')) email = userName;
        return string.IsNullOrWhiteSpace(email) ? null : email.Trim();
    }

    private async Task<Customer> EnsureCustomer(string userName, CancellationToken ct)
    {
        var owners = await FindOwnerCustomers(userName, ct);
        var existing = owners.Customers.FirstOrDefault(c => string.Equals(c.Reference, userName, StringComparison.Ordinal)) ?? owners.Customers.FirstOrDefault();
        if (existing != null) return existing;
        if (!owners.Complete) throw new BillingException(503, "Could not verify whether a billing account already exists. Try again.");

        var email = await EmailOf(userName) ?? throw new BillingException(422, "Your account has no email address, so a billing account cannot be created.");
        await using var claim = await _claims.ClaimAsync($"cust:{userName.ToLowerInvariant()}");
        var local = email.Split('@')[0];
        try
        {
            var created = await Call<CustomerResponse, CreateCustomerError>(
                () => _maxio.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = userName },
                    },
                }, cancellationToken: ct),
                e => e.TryGetCustomerErrorResponse1(out var b) ? b.ToString() : null);
            return created.Customer ?? throw new BillingException(502, "Billing system returned no customer.");
        }
        catch (BillingException ex) when (Unknown(ex))
        {
            // outcome unknown: look the customer up by the reference we sent
            var again = await FindOwnerCustomers(userName, ct);
            return again.Customers.FirstOrDefault() ?? throw new BillingException(502, "Billing account creation could not be confirmed. Try again.", ex);
        }
    }

    private async Task<Subscription> LoadOwned(string userName, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadSubscription(subscriptionId, ct);
        var owners = await FindOwnerCustomers(userName, ct);
        var customerId = sub.Customer?.Id;
        if (customerId is null || owners.Customers.All(c => c.Id != customerId))
        {
            if (!owners.Complete && customerId is not null) throw new BillingException(503, "Could not verify subscription ownership. Try again.");
            throw new BillingException(404, "Subscription not found.");
        }
        return sub;
    }

    private async Task<Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        try
        {
            var resp = await _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return resp.Subscription ?? throw new BillingException(404, "Subscription not found.");
        }
        catch (BillingException) { throw; }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.", ex);
        }
        catch (Exception ex) { throw Translate(ex); }
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents is null) throw new BillingException(502, "Billing system did not report the subscription balance.");
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.BalanceInCents,
            s.BalanceInCents <= 0, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    private static bool Is(SubscriptionState? state, params SubscriptionState[] any) => state != null && any.Any(a => a == state);

    // ---------------------------------------------------------------- shopper features

    public Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken ct) => Bounded(async t =>
    {
        var plan = await RequirePlan(planHandle, t);
        var customer = await EnsureCustomer(userName, t);
        await using var claim = await _claims.ClaimAsync($"sub:{userName.ToLowerInvariant()}:{plan.Handle}");

        var reference = Guid.NewGuid().ToString("N");
        Task<SubscriptionResponse> Create(CollectionMethod method) => Call<SubscriptionResponse, CreateSubscriptionError>(
            () => _maxio.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        PaymentCollectionMethod = method,
                        Reference = reference,
                    },
                },
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);

        try
        {
            SubscriptionResponse resp;
            try { resp = await Create(CollectionMethod.Remittance); }
            catch (BillingException ex) when (ex.StatusCode == 422 && ex.Message.Contains("collection", StringComparison.OrdinalIgnoreCase))
            {
                resp = await Create(CollectionMethod.Invoice);
            }
            return ToDto(resp.Subscription ?? throw new BillingException(502, "Billing system returned no subscription."));
        }
        catch (BillingException ex) when (Unknown(ex))
        {
            // outcome unknown: find the subscription by the reference we sent
            try
            {
                var found = await _maxio.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t);
                if (found.Subscription != null) return ToDto(found.Subscription);
            }
            catch (Exception) { }
            throw new BillingException(502, "The subscription could not be confirmed. Check your subscriptions before trying again.", ex);
        }
    }, ct);

    public Task<SubscriptionDto> GetSubscription(string userName, int id, CancellationToken ct) => Bounded(async t =>
        ToDto(await LoadOwned(userName, id, t)), ct);

    private Task<SubscriptionDto> StatusChange(string userName, int id, Func<Subscription, string?> precheck,
        Func<CancellationToken, Task<SubscriptionResponse>> act, Func<Subscription, bool> settled, CancellationToken ct) => Bounded(async t =>
    {
        var sub = await LoadOwned(userName, id, t);
        var problem = precheck(sub);
        if (problem != null) throw new BillingException(409, problem);
        await using var claim = await _claims.ClaimAsync($"st:{id}");
        try
        {
            var resp = await act(t);
            return ToDto(resp.Subscription ?? throw new BillingException(502, "Billing system returned no subscription."));
        }
        catch (BillingException ex) when (Unknown(ex))
        {
            // outcome unknown: re-read the subscription and settle from what Maxio holds
            var now = await ReadSubscription(id, t);
            if (settled(now)) return ToDto(now);
            throw new BillingException(502, "The outcome could not be confirmed. Check the subscription before trying again.", ex);
        }
    }, ct);

    public Task<SubscriptionDto> Pause(string userName, int id, CancellationToken ct) => StatusChange(userName, id,
        s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing) ? null : $"Only an active subscription can be paused (state is {s.State?.Value}).",
        t => Call<SubscriptionResponse, PauseSubscriptionError>(
            () => _maxio.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null),
        s => Is(s.State, SubscriptionState.OnHold, SubscriptionState.Paused), ct);

    public Task<SubscriptionDto> Resume(string userName, int id, CancellationToken ct) => StatusChange(userName, id,
        s => Is(s.State, SubscriptionState.OnHold, SubscriptionState.Paused) ? null : $"Only a paused subscription can be resumed (state is {s.State?.Value}).",
        t => Call<SubscriptionResponse, ResumeSubscriptionError>(
            () => _maxio.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null),
        s => !Is(s.State, SubscriptionState.OnHold, SubscriptionState.Paused), ct);

    public Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken ct) => StatusChange(userName, id,
        s => Is(s.State, SubscriptionState.Canceled, SubscriptionState.Expired) ? $"The subscription is already {s.State?.Value}." : null,
        t => Call<SubscriptionResponse, CancelSubscriptionError>(
            () => _maxio.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? b.ToString() : null),
        s => Is(s.State, SubscriptionState.Canceled), ct);

    public Task<SubscriptionDto> Restart(string userName, int id, CancellationToken ct) => StatusChange(userName, id,
        s => Is(s.State, SubscriptionState.Canceled) ? null : $"Only a cancelled subscription can be restarted (state is {s.State?.Value}).",
        t => Call<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _maxio.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true },
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null),
        s => !Is(s.State, SubscriptionState.Canceled), ct);

    public Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken ct) => Bounded(async t =>
    {
        var plan = await RequirePlan(planHandle, t);
        var sub = await LoadOwned(userName, id, t);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");

        await using var claim = await _claims.ClaimAsync($"st:{id}");
        try
        {
            if (Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
            {
                await Call<SubscriptionResponse, MigrateSubscriptionProductError>(
                    () => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle } },
                    }, cancellationToken: t),
                    e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);
            }
            else
            {
                await Call<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                    }, cancellationToken: t),
                    e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);
            }
        }
        catch (BillingException ex) when (Unknown(ex))
        {
            // settled by the re-read below
            _logger.LogWarning(ex, "Plan switch outcome unknown for {SubscriptionId}; re-reading", id);
        }

        var after = await ReadSubscription(id, t);
        if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(502, "Billing system did not move the subscription to the new plan.");
        return ToDto(after);
    }, ct);

    public Task<UsageDto> GetUsage(string userName, int id, string? date, CancellationToken ct) => Bounded(async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a calendar date in the form YYYY-MM-DD.");
        await LoadOwned(userName, id, t);

        var comps = await CallRaw(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));
        var metered = comps.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent).ToList();

        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var result = new List<UsageComponentDto>();
        var complete = true;
        foreach (var comp in metered)
        {
            var componentId = comp!.ComponentId!.Value;
            decimal total = 0;
            var any = false;
            var done = false;
            for (var page = 1; page <= MAX_USAGE_PAGES && !done; page++)
            {
                var p = page;
                var rows = await CallRaw(() => _maxio.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PAGE_SIZE,
                }, cancellationToken: t));
                foreach (var row in rows)
                {
                    var u = row.Usage;
                    if (u?.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    any = true;
                    total += QuantityOf(u);
                }
                if (rows.Count < PAGE_SIZE) done = true;
            }
            if (!done) complete = false;
            if (any) result.Add(new UsageComponentDto(componentId, comp.Name, comp.UnitName, total));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, complete);
    }, ct);

    private static decimal QuantityOf(Usage u)
    {
        var q = u.Quantity;
        if (q != null)
        {
            if (q.TryGetInt(out var i)) return i;
            if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        }
        throw new BillingException(502, "Billing system returned a usage quantity that could not be read.");
    }

    // ---------------------------------------------------------------- staff features

    private static string Slug(string s) => Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice) throw new BillingException(400, "monthlyPrice must be a non-negative amount with at most two decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");

        var catalogBrands = await _brands.ListAsync(t);
        var brandRow = catalogBrands.FirstOrDefault(b => string.Equals(b.Brand.Trim(), brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brandRow == null)
            throw new BillingException(422, $"Unknown brand '{brand}'. Brands in the catalog: {string.Join(", ", catalogBrands.Select(b => b.Brand))}.");

        var brandName = brandRow.Brand.Trim();
        var brandSlug = Slug(brandName);
        bool IsBrandFamily(ProductFamily? f) => f is { ArchivedAt: null } &&
            (string.Equals(f.Name?.Trim(), brandName, StringComparison.OrdinalIgnoreCase) || string.Equals(f.Handle, brandSlug, StringComparison.OrdinalIgnoreCase));

        var families = await CallRaw(() => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t));
        var family = families.Select(f => f.ProductFamily).FirstOrDefault(IsBrandFamily);

        if (family == null)
        {
            await using var famClaim = await _claims.ClaimAsync($"fam:{brandSlug}");
            try
            {
                var created = await Call<ProductFamilyResponse, CreateProductFamilyError>(
                    () => _maxio.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName } },
                    }, cancellationToken: t),
                    e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);
                family = created.ProductFamily;
            }
            catch (BillingException ex) when (Unknown(ex))
            {
                var again = await CallRaw(() => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t));
                family = again.Select(f => f.ProductFamily).FirstOrDefault(IsBrandFamily);
                if (family == null) throw new BillingException(502, "The brand's product family could not be confirmed. Try again.", ex);
            }
        }
        if (family?.Id is null) throw new BillingException(502, "Billing system returned no product family.");
        var familyId = family.Id.Value;

        var (existing, _) = await ListAllProducts(t);
        if (existing.Any(p => p.ProductFamily?.Id == familyId && string.Equals(p.Name?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(409, $"A plan named '{name.Trim()}' already exists for brand '{brandName}'.");

        await using var claim = await _claims.ClaimAsync($"plan:{brandSlug}:{Slug(name)}");
        var cents = (long)decimal.Round(monthlyPrice.Value * 100m);
        // Maxio does not generate a product handle on its own; derive one from the name, kept unique across the site.
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        if (existing.Any(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase))) handle = $"{brandSlug}-{handle}";
        if (existing.Any(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(409, $"A plan with handle '{handle}' already exists.");
        try
        {
            var resp = await Call<ProductResponse, CreateProductError>(
                () => _maxio.Products.CreateProduct(new CreateProductRequest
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
                            RequireCreditCard = false,
                        },
                    },
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);
            var made = resp.Product ?? throw new BillingException(502, "Billing system returned no product.");
            if (string.IsNullOrEmpty(made.Handle) && made.Id is int madeId)
            {
                var reread = await CallRaw(() => _maxio.Products.ReadProduct(new ReadProductRequest { ProductId = madeId }, cancellationToken: t));
                made = reread.Product ?? made;
            }
            return ToPlan(made);
        }
        catch (BillingException ex) when (Unknown(ex))
        {
            var (after, _) = await ListAllProducts(t);
            var found = after.FirstOrDefault(p => p.ProductFamily?.Id == familyId && string.Equals(p.Name?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (found != null) return ToPlan(found);
            throw new BillingException(502, "The plan could not be confirmed. Check the plan list before trying again.", ex);
        }
    }, ct);

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$")) throw new BillingException(400, "currency must be a 3-letter currency code.");
        if (price is null || price < 0) throw new BillingException(400, "price must be a non-negative amount.");
        var code = currency.Trim().ToUpperInvariant();

        ProductResponse product;
        try
        {
            product = await _maxio.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { throw new BillingException(404, "Plan not found.", ex); }
        catch (Exception ex) when (ex is not BillingException) { throw Translate(ex); }
        var pricePointId = product.Product?.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point to price.");

        await using var claim = await _claims.ClaimAsync($"cur:{planId}:{code}");
        async Task<ProductPricePoint?> ReadPoint() => (await CallRaw(() => _maxio.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: t))).PricePoint;

        var point = await ReadPoint();
        if (point?.Type == PricePointType.Custom) throw new BillingException(422, "Prices of a custom price point cannot be changed here.");
        var existing = point?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));

        try
        {
            if (existing?.Id is int existingId)
            {
                await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                    () => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price.Value }] },
                    }, cancellationToken: t),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? MapErrors(b.Errors) : null);
            }
            else
            {
                if (decimal.Truncate(price.Value) != price.Value) throw new BillingException(422, "price must be a whole number of currency units.");
                await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _maxio.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }],
                        },
                    }, cancellationToken: t),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? MapErrors(b.Errors) : null);
            }
        }
        catch (BillingException ex) when (Unknown(ex))
        {
            var after = await ReadPoint();
            var hit = after?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            if (hit?.Price is null || (decimal)hit.Price.Value != price.Value)
                throw new BillingException(502, "The currency price could not be confirmed. Check the plan before trying again.", ex);
        }
        return new CurrencyPriceDto(planId, pricePointId, code, price.Value);
    }, ct);

    public Task<NextBillingDateDto> SetNextBillingDate(int id, string? date, CancellationToken ct) => Bounded(async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a calendar date in the form YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow)) throw new BillingException(400, "date must be in the future.");

        var sub = await ReadSubscription(id, t);
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure))
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' is not billed, so its billing date cannot be set.");

        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        await using var claim = await _claims.ClaimAsync($"nbd:{id}");
        try
        {
            await Call<SubscriptionResponse, UpdateSubscriptionError>(
                () => _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);
        }
        catch (BillingException ex) when (Unknown(ex))
        {
            // settled below by the re-read
            _logger.LogWarning(ex, "Next billing date write outcome unknown for {SubscriptionId}; re-reading", id);
        }

        var after = await ReadSubscription(id, t);
        if (after.CurrentPeriodEndsAt is null || DateOnly.FromDateTime(after.CurrentPeriodEndsAt.Value.UtcDateTime) != day)
            throw new BillingException(502, "Billing system did not apply the new billing date.");
        return new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), after.State?.Value);
    }, ct);
}
