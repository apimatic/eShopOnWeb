using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A refusal the endpoint answers with a 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>In-process claims: a second caller asking for the same write while the first is running is refused.</summary>
public class BillingClaims
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _claims = new();

    public IDisposable Claim(string key)
    {
        if (!_claims.TryAdd(key, DateTimeOffset.UtcNow))
        {
            throw new BillingException(409, "The same request is already being processed. Try again shortly.");
        }
        return new Releaser(_claims, key);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly ConcurrentDictionary<string, DateTimeOffset> _claims;
        private readonly string _key;
        public Releaser(ConcurrentDictionary<string, DateTimeOffset> claims, string key) { _claims = claims; _key = key; }
        public void Dispose() => _claims.TryRemove(_key, out _);
    }
}

public record PlanDto(int? Id, string? Handle, string? Name, string? Brand, decimal MonthlyPrice, string? Currency);
public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool Paid, bool PaidCheckComplete,
    long? BalanceInCents, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt);
public record UsageItemDto(int ComponentId, string? Component, string? Unit, decimal Quantity);
public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<UsageItemDto> Usage, bool Truncated);
public record CurrencyPriceDto(string Currency, int Price, string? FormattedPrice);

public class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingClaims _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, BillingClaims claims,
        UserManager<ApplicationUser> users, IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _users = users;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- error translation

    private static BillingException Translate(SdkException ex, string? detail = null)
    {
        switch (ex)
        {
            case SdkTimeoutException:
                return new BillingException(504, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                return new BillingException(502, "The billing system is unreachable.", ex);
            case AuthSchemeException:
                return new BillingException(502, "The billing system credentials are not accepted.", ex);
            case ResponseDeserializationException rde:
                return new BillingException(rde.StatusCode is >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError ? 422 : 502,
                    "The billing system returned a response that could not be processed.", ex);
            case ApiException api:
                var code = (int)api.StatusCode;
                var text = string.IsNullOrWhiteSpace(detail) ? $"The billing system refused the request (HTTP {code})." : detail!;
                int status = code switch
                {
                    404 => 404,
                    401 or 403 => 502,
                    429 => 503,
                    409 => 409,
                    >= 400 and < 500 => 422,
                    _ => 502
                };
                return new BillingException(status, text, ex);
            default:
                return new BillingException(502, "The billing system call failed.", ex);
        }
    }

    private static string? Join(IReadOnlyList<string>? errors) =>
        errors is { Count: > 0 } ? string.Join("; ", errors) : null;

    /// <summary>Case B operation.</summary>
    private static async Task<T> Raw<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) { throw Translate(ex, SafeText(ex.Error)); }
        catch (SdkException ex) { throw Translate(ex); }
    }

    /// <summary>Case A operation.</summary>
    private static async Task<T> Typed<T, TE>(Func<Task<T>> call, Func<TE, string?> describe) where TE : ApiError
    {
        try { return await call(); }
        catch (ApiException<TE> ex)
        {
            string? text = describe(ex.Error);
            if (text is null && ex.Error.TryGetRawError(out var raw)) { text = SafeText(raw); }
            throw Translate(ex, text);
        }
        catch (SdkException ex) { throw Translate(ex); }
    }

    private static string? SafeText(RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            return string.IsNullOrWhiteSpace(s) ? null : (s.Length > 500 ? s[..500] : s);
        }
        catch { return null; }
    }

    private static string? ErrList(MaxioAdvancedBilling.Errors.CreateSubscriptionError e) =>
        e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null;

    // ---------------------------------------------------------------- plans

    private async Task<(List<Product> Products, bool Truncated)> ListAllProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (int page = 1; page <= MaxPages; page++)
        {
            var batch = await Raw(() => _client.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct));
            if (batch.Count == 0) { return (all, false); }
            all.AddRange(batch.Where(b => b.Product is not null).Select(b => b.Product));
            if (batch.Count < PageSize) { return (all, false); }
        }
        return (all, true);
    }

    private static bool Subscribable(Product p) => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle);

    private static PlanDto ToDto(Product p) => new(p.Id, p.Handle, p.Name, p.ProductFamily?.Name,
        (p.PriceInCents ?? 0) / 100m, null);

    public async Task<PlansResponse> ListPlans(CancellationToken ct)
    {
        var (products, truncated) = await ListAllProducts(ct);
        return new PlansResponse(products.Where(Subscribable).Select(ToDto).ToList(), truncated);
    }

    private async Task<Product> FindPlanByHandle(string handle, CancellationToken ct)
    {
        var (products, truncated) = await ListAllProducts(ct);
        var plan = products.FirstOrDefault(p => Subscribable(p) && string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (truncated) { throw new BillingException(502, "The plan catalog is too large to verify."); }
            throw new BillingException(404, $"There is no plan with handle '{handle}' that can be subscribed to.");
        }
        return plan;
    }

    // ---------------------------------------------------------------- shopper -> customer

    private async Task<int> EnsureCustomer(string userName, CancellationToken ct)
    {
        try
        {
            var found = await Raw(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct));
            if (found.Customer?.Id is int existing) { return existing; }
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { }

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new BillingException(422, "The account has no email address, so a billing customer cannot be created.");
        }
        var local = email.Split('@')[0];

        using var claim = _claims.Claim($"cust:{userName}");
        var created = await Typed<CustomerResponse, MaxioAdvancedBilling.Errors.CreateCustomerError>(
            () => _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = userName, Email = email, Reference = userName }
                }
            }, cancellationToken: ct),
            e => e.TryGetCustomerErrorResponse1(out var c) ? c.ToString() : null);
        return created.Customer?.Id ?? throw new BillingException(502, "The billing system did not return the new customer.");
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await Raw(() => _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    private async Task<Subscription> ReadOwned(int id, string userName, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSub(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!string.Equals(sub.Customer?.Reference, userName, StringComparison.Ordinal))
        {
            throw new BillingException(404, "Subscription not found.");
        }
        return sub;
    }

    private async Task<SubscriptionDto> ToView(Subscription sub, CancellationToken ct)
    {
        bool openDue = false;
        bool complete = true;
        if (sub.Id is int sid)
        {
            for (int page = 1; ; page++)
            {
                if (page > 10) { complete = false; break; }
                var inv = await Raw(() => _client.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = sid,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: ct));
                var list = inv.Invoices ?? [];
                foreach (var i in list)
                {
                    if (decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) { openDue = true; }
                }
                if (openDue || list.Count < PageSize) { break; }
            }
        }
        bool paid = (sub.BalanceInCents ?? 0) <= 0 && !openDue && complete;
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.ToString(), sub.Product?.Handle, sub.Product?.Name, paid, complete,
            sub.BalanceInCents, sub.CurrentPeriodEndsAt, sub.CanceledAt);
    }

    public async Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) { throw new BillingException(400, "planHandle is required."); }
        var plan = await FindPlanByHandle(planHandle.Trim(), ct);
        var customerId = await EnsureCustomer(userName, ct);

        using var claim = _claims.Claim($"sub:{userName}:{plan.Handle}");

        var existing = await Raw(() => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        if (existing.Any(s => s.Subscription?.Product?.Handle == plan.Handle &&
                              s.Subscription.State != SubscriptionState.Canceled && s.Subscription.State != SubscriptionState.Expired))
        {
            throw new BillingException(409, "You already have a subscription to this plan.");
        }

        var site = await Raw(() => _client.Sites.ReadSite(cancellationToken: ct));
        var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var created = await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>(
            () => _client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method
                    }
                }
            }, cancellationToken: ct), ErrList);
        var sub = created.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription.");
        _logger.LogInformation("Subscribed {User} to {Plan} (subscription {Id})", userName, plan.Handle, sub.Id);
        return await ToView(sub, ct);
    }

    public async Task<SubscriptionDto> Get(string userName, int id, CancellationToken ct) =>
        await ToView(await ReadOwned(id, userName, ct), ct);

    public async Task<SubscriptionDto> Pause(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(id, userName, ct);
        if (sub.State == SubscriptionState.OnHold) { throw new BillingException(409, "The subscription is already paused."); }
        using var claim = _claims.Claim($"sub-op:{id}");
        var r = await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest
            { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);
        return await ToView(r.Subscription ?? await ReadSub(id, ct), ct);
    }

    public async Task<SubscriptionDto> Resume(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(id, userName, ct);
        if (sub.State != SubscriptionState.OnHold) { throw new BillingException(409, "Only a paused subscription can be resumed."); }
        using var claim = _claims.Claim($"sub-op:{id}");
        var r = await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest
            { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);
        return await ToView(r.Subscription ?? await ReadSub(id, ct), ct);
    }

    public async Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(id, userName, ct);
        if (sub.State == SubscriptionState.Canceled) { throw new BillingException(409, "The subscription is already cancelled."); }
        using var claim = _claims.Claim($"sub-op:{id}");
        var r = await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.CancelSubscriptionError>(
            () => _client.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
            { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetCancelSubscriptionErrorResponse(out var c) ? c.ToString() : null);
        return await ToView(r.Subscription ?? await ReadSub(id, ct), ct);
    }

    public async Task<SubscriptionDto> Restart(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(id, userName, ct);
        if (sub.State != SubscriptionState.Canceled && sub.State != SubscriptionState.Unpaid && sub.State != SubscriptionState.TrialEnded)
        {
            throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        }
        using var claim = _claims.Claim($"sub-op:{id}");
        var r = await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);
        return await ToView(r.Subscription ?? await ReadSub(id, ct), ct);
    }

    public async Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) { throw new BillingException(400, "planHandle is required."); }
        var sub = await ReadOwned(id, userName, ct);
        var plan = await FindPlanByHandle(planHandle.Trim(), ct);
        if (sub.Product?.Handle == plan.Handle) { throw new BillingException(409, "The subscription is already on that plan."); }

        using var claim = _claims.Claim($"sub-op:{id}");
        bool live = sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing;
        if (live)
        {
            await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);
        }
        else
        {
            await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);
        }

        var after = await ReadSub(id, ct);
        if (after.Product?.Handle != plan.Handle)
        {
            throw new BillingException(409, "The plan change was not applied by the billing system.");
        }
        return await ToView(after, ct);
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageResponse> Usage(string userName, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required and must be a real calendar date formatted YYYY-MM-DD.");
        }
        await ReadOwned(id, userName, ct);

        var comps = await Raw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component).Where(c => c is not null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId.HasValue).ToList();

        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var items = new List<UsageItemDto>();
        bool truncated = false;
        foreach (var c in metered)
        {
            decimal total = 0;
            bool any = false;
            for (int page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var batch = await Raw(() => _client.SubscriptionComponents.ListUsages(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage).Where(u => u is not null))
                {
                    if (u.CreatedAt is not { } created || DateOnly.FromDateTime(created.DateTime) != day) { continue; }
                    decimal q = 0;
                    if (u.Quantity is { } qty)
                    {
                        if (qty.TryGetInt(out var qi)) { q = qi; }
                        else if (qty.TryGetString(out var qs) && decimal.TryParse(qs, NumberStyles.Number, CultureInfo.InvariantCulture, out var qd)) { q = qd; }
                    }
                    total += q;
                    any = true;
                }
                if (batch.Count < PageSize) { break; }
            }
            if (any) { items.Add(new UsageItemDto(c!.ComponentId!.Value, c.Name, c.UnitName, total)); }
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), items, truncated);
    }

    // ---------------------------------------------------------------- staff

    public async Task<PlanDto> AddPlan(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) { throw new BillingException(400, "name is required."); }
        if (monthlyPrice is null) { throw new BillingException(400, "monthlyPrice is required."); }
        if (string.IsNullOrWhiteSpace(brand)) { throw new BillingException(400, "brand is required."); }
        if (monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice) { throw new BillingException(422, "monthlyPrice must be a non-negative amount with at most 2 decimals."); }

        var brands = await _brands.ListAsync(ct);
        var catalogBrand = brands.FirstOrDefault(b => string.Equals(b.Brand?.Trim(), brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand is null) { throw new BillingException(422, $"'{brand}' is not a brand in the shop's catalog."); }
        var brandName = catalogBrand.Brand.Trim();

        var handle = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (handle.Length == 0) { throw new BillingException(422, "name must contain letters or digits."); }

        using var claim = _claims.Claim($"plan:{handle}");

        var families = await Raw(() => _client.ProductFamilies.ListProductFamilies(
            new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
        var family = families.Select(f => f.ProductFamily).FirstOrDefault(f => f is not null && f.ArchivedAt is null &&
            string.Equals(f.Name?.Trim(), brandName, StringComparison.OrdinalIgnoreCase));
        int? familyId = family?.Id;
        if (familyId is null)
        {
            using var famClaim = _claims.Claim($"fam:{brandName.ToLowerInvariant()}");
            var createdFamily = await Typed<ProductFamilyResponse, MaxioAdvancedBilling.Errors.CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName } }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);
            familyId = createdFamily.ProductFamily?.Id ?? throw new BillingException(502, "The billing system did not return the product family.");
        }

        var created = await Typed<ProductResponse, MaxioAdvancedBilling.Errors.CreateProductError>(
            () => _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
            {
                ProductFamilyId = familyId.Value.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Handle = handle,
                        Description = name.Trim(),
                        PriceInCents = (long)(monthlyPrice.Value * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false
                    }
                }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);
        var p = created.Product ?? throw new BillingException(502, "The billing system did not return the plan.");
        return ToDto(p) with { Brand = brandName };
    }

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) { throw new BillingException(400, "currency is required."); }
        if (price is null) { throw new BillingException(400, "price is required."); }
        var code = currency.Trim().ToUpperInvariant();
        if (price < 0 || decimal.Round(price.Value, 0) != price || price > int.MaxValue)
        {
            throw new BillingException(422, "price must be a non-negative whole amount; the billing system's currency price takes whole units.");
        }

        var (products, _) = await ListAllProducts(ct);
        var plan = products.FirstOrDefault(p => p.Id == planId && p.ArchivedAt is null)
            ?? throw new BillingException(404, "Plan not found.");
        if (plan.DefaultProductPricePointId is not int pricePointId) { throw new BillingException(409, "The plan has no price point to price."); }

        var site = await Raw(() => _client.Sites.ReadSite(cancellationToken: ct));
        var allowed = site.Site?.NonPrimaryCurrencies ?? [];
        if (string.Equals(site.Site?.Currency, code, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(422, $"{code} is the site's primary currency; price it in another currency.");
        }
        if (!allowed.Contains(code, StringComparer.OrdinalIgnoreCase))
        {
            throw new BillingException(422, $"{code} is not an enabled secondary currency. Enabled: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}.");
        }

        using var claim = _claims.Claim($"ccy:{planId}:{code}");
        var minor = price.Value * 100m;
        var r = await Typed<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(
            () => _client.ProductPricePoints.CreateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices =
                    [
                        new CreateProductCurrencyPrice { Currency = code, Price = (int)Math.Round(price.Value, 0), Role = CurrencyPriceRole.Baseline }
                    ]
                }
            }, cancellationToken: ct),
            e => e.TryGetErrorArrayMapResponse1(out var m) ? m.ToString() : null);
        var cp = r.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        return new CurrencyPriceDto(code, (int)Math.Round(price.Value, 0), cp?.FormattedPrice);
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required and must be a real calendar date formatted YYYY-MM-DD.");
        }
        var sub = await ReadSub(id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
        {
            throw new BillingException(409, $"A subscription in state '{sub.State}' is not billed, so its next billing date cannot be set.");
        }
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (target <= DateTimeOffset.UtcNow) { throw new BillingException(422, "The next billing date must be in the future."); }

        using var claim = _claims.Claim($"sub-op:{id}");
        await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);

        var after = await ReadSub(id, ct);
        if (after.CurrentPeriodEndsAt is not { } ends || DateOnly.FromDateTime(ends.DateTime) != day)
        {
            throw new BillingException(409, "The billing system did not apply the new billing date.");
        }
        return await ToView(after, ct);
    }
}
