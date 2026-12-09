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
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using ReqCustomers = MaxioAdvancedBilling.Requests.Customers;
using ReqProducts = MaxioAdvancedBilling.Requests.Products;
using ReqFamilies = MaxioAdvancedBilling.Requests.ProductFamilies;
using ReqPricePoints = MaxioAdvancedBilling.Requests.ProductPricePoints;
using ReqSubs = MaxioAdvancedBilling.Requests.Subscriptions;
using ReqStatus = MaxioAdvancedBilling.Requests.SubscriptionStatus;
using ReqSubProducts = MaxioAdvancedBilling.Requests.SubscriptionProducts;
using ReqComponents = MaxioAdvancedBilling.Requests.SubscriptionComponents;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Thrown when a write's connection failed after Maxio may have acted; the caller settles it by re-reading.</summary>
public class UnknownOutcomeException : BillingException
{
    public UnknownOutcomeException(int status, string message, Exception inner) : base(status, message, inner) { }
}

/// <summary>Thrown when a write's outcome could not be confirmed; its claim is kept until it expires.</summary>
public class OutcomeUnconfirmedException : BillingException
{
    public OutcomeUnconfirmedException() : base(502, "The outcome of the billing change could not be confirmed; please check the subscription before retrying.") { }
}

public class BillingService : IBillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimExpiry = TimeSpan.FromMinutes(5);
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> log)
    {
        _client = client; _db = db; _brands = brands; _users = users; _log = log;
    }

    // ---------------------------------------------------------------- helpers

    private static CancellationTokenSource Bound(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static string Reference(string? caller)
    {
        var r = caller?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(r)) throw new BillingException(401, "The caller's identity is missing from the token.");
        return r;
    }

    internal static string Slug(string value) =>
        Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private static string Join(IEnumerable<string>? errors) => errors == null ? "" : string.Join("; ", errors);

    private static BillingException FromStatus(HttpStatusCode status, string reason)
    {
        var code = (int)status;
        if (code is 401 or 403) return new BillingException(502, "The billing provider is unavailable.");
        if (code == 429) return new BillingException(503, "The billing provider is busy; try again later.");
        if (code == 404) return new BillingException(404, reason);
        if (code is >= 400 and < 500) return new BillingException(422, reason);
        return new BillingException(502, "The billing provider failed to process the request.");
    }

    private static string RawReason(RawError raw)
    {
        try { var s = raw.ReadAsString(); return string.IsNullOrWhiteSpace(s) ? "Maxio refused the request." : (s.Length > 300 ? s[..300] : s); }
        catch { return "Maxio refused the request."; }
    }

    private static string ListReason(bool ok, ErrorListResponse1? body) =>
        ok ? Join(body!.Errors) : "Maxio refused the request.";

    private Exception Translate(Exception ex)
    {
        switch (ex)
        {
            case BillingException b: return b;
            case ApiException<RawError> a: return FromStatus(a.StatusCode, RawReason(a.Error));
            case ApiException<CreateCustomerError> a:
                return FromStatus(a.StatusCode, a.Error.TryGetRawError(out var cr) ? RawReason(cr) : "Maxio refused the customer details.");
            case ApiException<CreateProductError> a: return FromStatus(a.StatusCode, ListReason(a.Error.TryGetErrorListResponse1(out var l1), l1));
            case ApiException<CreateProductFamilyError> a: return FromStatus(a.StatusCode, ListReason(a.Error.TryGetErrorListResponse1(out var l2), l2));
            case ApiException<CreateSubscriptionError> a: return FromStatus(a.StatusCode, ListReason(a.Error.TryGetErrorListResponse1(out var l3), l3));
            case ApiException<UpdateSubscriptionError> a: return FromStatus(a.StatusCode, ListReason(a.Error.TryGetErrorListResponse1(out var l4), l4));
            case ApiException<PauseSubscriptionError> a: return FromStatus(a.StatusCode, ListReason(a.Error.TryGetErrorListResponse1(out var l5), l5));
            case ApiException<ResumeSubscriptionError> a: return FromStatus(a.StatusCode, ListReason(a.Error.TryGetErrorListResponse1(out var l6), l6));
            case ApiException<ReactivateSubscriptionError> a: return FromStatus(a.StatusCode, ListReason(a.Error.TryGetErrorListResponse1(out var l7), l7));
            case ApiException<MigrateSubscriptionProductError> a: return FromStatus(a.StatusCode, ListReason(a.Error.TryGetErrorListResponse1(out var l8), l8));
            case ApiException<CancelSubscriptionError> a:
                return FromStatus(a.StatusCode, a.Error.TryGetRawError(out var xr) ? RawReason(xr) : "Maxio refused the cancellation.");
            case ApiException<CreateProductCurrencyPricesError> a:
                return FromStatus(a.StatusCode, a.Error.TryGetErrorArrayMapResponse1(out var em)
                    ? "Maxio refused the currency price: " + string.Join("; ", em.Errors?.Select(kv => kv.Key + ": " + kv.Value) ?? Array.Empty<string>())
                    : "Maxio refused the request.");
            case SdkTimeoutException t: return new UnknownOutcomeException(504, "The billing provider did not answer in time.", t);
            case SdkConnectionException c: return new UnknownOutcomeException(502, "The billing provider is unreachable.", c);
            case ResponseDeserializationException d when (int)d.StatusCode is >= 200 and < 300:
                return new UnknownOutcomeException(502, "The billing provider returned a response that could not be processed.", d);
            case ApiException d: return FromStatus(d.StatusCode, "Maxio refused the request.");
            case AuthSchemeException: return new BillingException(502, "The billing provider credentials are missing or rejected.", ex);
            default: return ex;
        }
    }

    private async Task<T> Call<T>(Func<Task<T>> f)
    {
        try { return await f(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var t = Translate(ex);
            if (ReferenceEquals(t, ex)) throw;
            if (t is not BillingException { StatusCode: 404 })
                _log.LogWarning("Maxio call failed: {Type} -> {Status} {Message}", ex.GetType().Name, (t as BillingException)?.StatusCode, t.Message);
            throw t;
        }
    }

    /// <summary>Runs a write; if its connection failed after Maxio may have acted, re-reads to settle the outcome.</summary>
    private async Task<T> Write<T>(Func<Task<T?>> write, Func<Task<T?>> reread) where T : class
    {
        try { return await Call(write) ?? throw new BillingException(502, "The billing provider returned an empty answer."); }
        catch (UnknownOutcomeException)
        {
            T? found = null;
            try { found = await Call(reread); } catch (BillingException) { }
            return found ?? throw new OutcomeUnconfirmedException();
        }
    }

    private static bool IsDuplicate(Exception ex) => ex is DbUpdateException or InvalidOperationException or ArgumentException;

    /// <summary>claim -> SDK call -> release. The primary key refuses a second concurrent claim.</summary>
    private async Task<T> Claimed<T>(string key, Func<Task<T>> body, string conflict)
    {
        key = key.Length > 256 ? key[..256] : key;
        var existing = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (existing != null && DateTime.UtcNow - existing.CreatedAtUtc > ClaimExpiry)
        {
            _db.BillingClaims.Remove(existing);
            await _db.SaveChangesAsync();
        }
        var claim = new BillingClaim { Key = key, CreatedAtUtc = DateTime.UtcNow };
        try
        {
            _db.BillingClaims.Add(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (IsDuplicate(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, conflict);
        }
        var keep = false;
        try { return await body(); }
        catch (OutcomeUnconfirmedException) { keep = true; throw; }
        finally
        {
            if (!keep)
            {
                _db.BillingClaims.Remove(claim);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }
    }

    // ---------------------------------------------------------------- plans

    private async Task<List<Product>> ListOfferedProducts()
    {
        var brands = (await _brands.ListAsync()).Select(b => b.Brand.Trim().ToLowerInvariant()).ToHashSet();
        var result = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) throw new BillingException(502, "The plan catalog is too large to list.");
            var items = await Call(() => _client.Products.ListProducts(new ReqProducts.ListProductsRequest { Page = page, PerPage = PageSize }));
            foreach (var p in items.Select(i => i.Product))
            {
                if (p == null || p.ArchivedAt != null || p.Handle == null) continue;
                var fam = p.ProductFamily?.Name?.Trim().ToLowerInvariant();
                if (fam != null && brands.Contains(fam)) result.Add(p);
            }
            if (items.Count < PageSize) break;
        }
        return result;
    }

    private static PlanDto ToPlan(Product p) =>
        new(p.Id ?? 0, p.Handle!, p.Name ?? p.Handle!, p.Description, p.ProductFamily?.Name, p.PriceInCents ?? 0);

    public async Task<List<PlanDto>> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Bound(ct);
        return (await ListOfferedProducts()).Select(ToPlan).ToList();
    }

    private async Task<Product> RequireOffered(string? handle)
    {
        var h = handle?.Trim();
        if (string.IsNullOrEmpty(h)) throw new BillingException(400, "planHandle is required.");
        var offered = await ListOfferedProducts();
        return offered.FirstOrDefault(p => string.Equals(p.Handle, h, StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(400, $"'{h}' is not a plan that is offered.");
    }

    // ---------------------------------------------------------------- site

    private static Site? _site;
    private async Task<Site> GetSite()
    {
        if (_site != null) return _site;
        var s = (await Call(() => _client.Sites.ReadSite())).Site;
        return _site = s;
    }

    // ---------------------------------------------------------------- subscriptions

    private static string StateOf(Subscription s) => s.State?.Value ?? "unknown";

    private static SubscriptionView ToView(Subscription s)
    {
        if (s.BalanceInCents == null) throw new BillingException(502, "The billing balance is unavailable.");
        return new SubscriptionView(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, StateOf(s), s.BalanceInCents <= 0,
            s.BalanceInCents.Value, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    private async Task<Subscription> ReadSub(int id)
    {
        try
        {
            return (await Call(() => _client.Subscriptions.ReadSubscription(new ReqSubs.ReadSubscriptionRequest { SubscriptionId = id }))).Subscription
                ?? throw new BillingException(404, "Subscription not found.");
        }
        catch (BillingException b) when (b.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
    }

    private async Task<Subscription> GetOwned(string? caller, int id)
    {
        var reference = Reference(caller);
        var sub = await ReadSub(id);
        if (!string.Equals(sub.Customer?.Reference?.Trim(), reference, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Customer?> FindCustomer(string reference)
    {
        try
        {
            return (await Call(() => _client.Customers.ReadCustomerByReference(new ReqCustomers.ReadCustomerByReferenceRequest { Reference = reference }))).Customer;
        }
        catch (BillingException b) when (b.StatusCode == 404) { return null; }
    }

    private async Task<int> CustomerId(string reference)
    {
        var existing = await FindCustomer(reference);
        if (existing?.Id != null) return existing.Id.Value;

        var user = await _users.FindByNameAsync(reference);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email)) throw new BillingException(400, "The account has no e-mail address, so a billing customer cannot be created.");
        var first = email.Split('@')[0];
        try
        {
            return await Claimed($"customer:{reference}", async () =>
            {
                var c = await Write<Customer>(
                    async () => (await _client.Customers.CreateCustomer(new ReqCustomers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = first, LastName = "(eShop)", Email = email, Reference = reference } }
                    })).Customer,
                    async () => await FindCustomer(reference));
                return c.Id ?? throw new BillingException(502, "The billing customer could not be created.");
            }, "customer creation in progress");
        }
        catch (BillingException b) when (b.StatusCode == 409)
        {
            var again = await FindCustomer(reference);
            return again?.Id ?? throw b;
        }
    }

    public async Task<SubscriptionView> SubscribeAsync(string? caller, string? planHandle, CancellationToken ct)
    {
        using var cts = Bound(ct);
        var reference = Reference(caller);
        var plan = await RequireOffered(planHandle);
        var handle = plan.Handle!;
        return await Claimed($"subscribe:{reference}:{handle.ToLowerInvariant()}", async () =>
        {
            var customerId = await CustomerId(reference);
            async Task<List<Subscription>> Mine() =>
                (await Call(() => _client.Customers.ListCustomerSubscriptions(new ReqCustomers.ListCustomerSubscriptionsRequest { CustomerId = customerId })))
                    .Select(r => r.Subscription).Where(s => s != null).Select(s => s!)
                    .Where(s => string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase)).ToList();

            var before = await Mine();
            var held = before.FirstOrDefault(s => s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.FailedToCreate);
            if (held != null) throw new BillingException(409, "You already hold a subscription to this plan.");

            var site = await GetSite();
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var knownIds = before.Select(s => s.Id).ToHashSet();
            var sub = await Write<Subscription>(
                async () => (await _client.Subscriptions.CreateSubscription(new ReqSubs.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { ProductHandle = handle, CustomerId = customerId, PaymentCollectionMethod = method } }
                })).Subscription,
                async () => (await Mine()).FirstOrDefault(s => !knownIds.Contains(s.Id)));
            _log.LogInformation("Subscribed a shopper to {Plan} as subscription {Id}", handle, sub.Id);
            return ToView(sub);
        }, "A subscription request for this plan is already in progress.");
    }

    public async Task<SubscriptionView> GetAsync(string? caller, int id, CancellationToken ct)
    {
        using var cts = Bound(ct);
        return ToView(await GetOwned(caller, id));
    }

    private async Task<SubscriptionView> StateChange(string? caller, int id, Func<Subscription, string?> precheck,
        Func<Task<Subscription?>> write, Func<Subscription, bool> achieved, CancellationToken ct)
    {
        using var cts = Bound(ct);
        var sub = await GetOwned(caller, id);
        var problem = precheck(sub);
        if (problem != null) throw new BillingException(409, problem);
        return await Claimed($"subop:{id}", async () =>
        {
            var result = await Write(write, async () =>
            {
                var again = await ReadSub(id);
                return achieved(again) ? again : null;
            });
            return ToView(result);
        }, "Another change to this subscription is in progress.");
    }

    public Task<SubscriptionView> PauseAsync(string? caller, int id, CancellationToken ct) =>
        StateChange(caller, id,
            s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing ? null : $"Subscription is {StateOf(s)}; only an active or trialing subscription can be paused.",
            async () => (await _client.SubscriptionStatus.PauseSubscription(new ReqStatus.PauseSubscriptionRequest { SubscriptionId = id })).Subscription,
            s => s.State == SubscriptionState.OnHold, ct);

    public Task<SubscriptionView> ResumeAsync(string? caller, int id, CancellationToken ct) =>
        StateChange(caller, id,
            s => s.State == SubscriptionState.OnHold ? null : $"Subscription is {StateOf(s)}; only a paused subscription can be resumed.",
            async () => (await _client.SubscriptionStatus.ResumeSubscription(new ReqStatus.ResumeSubscriptionRequest { SubscriptionId = id })).Subscription,
            s => s.State != SubscriptionState.OnHold, ct);

    public Task<SubscriptionView> CancelAsync(string? caller, int id, string? reason, CancellationToken ct) =>
        StateChange(caller, id,
            s => s.State == SubscriptionState.Canceled ? "Subscription is already canceled."
                : s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate ? $"Subscription is {StateOf(s)} and cannot be canceled." : null,
            async () => (await _client.SubscriptionStatus.CancelSubscription(new ReqStatus.CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = string.IsNullOrWhiteSpace(reason) ? null : new CancellationRequest { Subscription = new CancellationOptions { CancellationMessage = reason } }
            })).Subscription,
            s => s.State == SubscriptionState.Canceled, ct);

    public Task<SubscriptionView> RestartAsync(string? caller, int id, CancellationToken ct) =>
        StateChange(caller, id,
            s => s.State == SubscriptionState.Canceled ? null : $"Subscription is {StateOf(s)}; only a canceled subscription can be restarted.",
            async () => (await _client.SubscriptionStatus.ReactivateSubscription(new ReqStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            })).Subscription,
            s => s.State != SubscriptionState.Canceled, ct);

    public async Task<SubscriptionView> SwitchAsync(string? caller, int id, string? planHandle, CancellationToken ct)
    {
        using var cts = Bound(ct);
        var sub = await GetOwned(caller, id);
        var plan = await RequireOffered(planHandle);
        var target = plan.Handle!;
        if (string.Equals(sub.Product?.Handle, target, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on this plan.");
        var live = sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing;
        return await Claimed($"subop:{id}", async () =>
        {
            Func<Task<Subscription?>> write = live
                ? async () => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new ReqSubProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target, PreservePeriod = true } }
                })).Subscription
                : async () => (await _client.Subscriptions.UpdateSubscription(new ReqSubs.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } }
                })).Subscription;
            var result = await Write(write,
                async () => { var a = await ReadSub(id); return string.Equals(a.Product?.Handle, target, StringComparison.OrdinalIgnoreCase) ? a : null; });
            if (!string.Equals(result.Product?.Handle, target, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(502, "The plan change was not applied.");
            return ToView(result);
        }, "Another change to this subscription is in progress.");
    }

    // ---------------------------------------------------------------- usage

    private static decimal Qty(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "A usage quantity could not be read.");
    }

    public async Task<UsageView> GetUsageAsync(string? caller, int id, string? date, CancellationToken ct)
    {
        using var cts = Bound(ct);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        await GetOwned(caller, id);

        var comps = (await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(new ReqComponents.ListSubscriptionComponentsRequest { SubscriptionId = id })))
            .Select(c => c.Component).Where(c => c != null && c.ComponentId != null && c.ArchivedAt == null && c.Kind == ComponentKind.MeteredComponent).ToList();

        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var view = new UsageView(date!, new List<UsageComponent>());
        foreach (var c in comps)
        {
            var entries = new List<UsageEntry>();
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) throw new BillingException(502, "Usage is too large to read.");
                var items = await Call(() => _client.SubscriptionComponents.ListUsages(new ReqComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    SinceDate = since, UntilDate = until, Page = page, PerPage = PageSize
                }));
                foreach (var u in items.Select(i => i.Usage))
                {
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) == day)
                        entries.Add(new UsageEntry(u.Id, Qty(u.Quantity), u.Memo, at));
                }
                if (items.Count < PageSize) break;
            }
            view.Components.Add(new UsageComponent(c!.ComponentId, c.ComponentHandle, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries));
        }
        return view;
    }

    // ---------------------------------------------------------------- staff

    public async Task<CreatedPlanDto> CreatePlanAsync(string? name, decimal? price, string? brand, CancellationToken ct)
    {
        using var cts = Bound(ct);
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (price == null || price < 0 || decimal.Round(price.Value, 2) != price) throw new BillingException(400, "monthlyPrice must be zero or more with at most 2 decimals.");
        var catalogBrands = (await _brands.ListAsync()).Select(b => b.Brand).ToList();
        var canonical = catalogBrands.FirstOrDefault(b => string.Equals(b.Trim(), brand?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(400, "brand must be one of: " + string.Join(", ", catalogBrands));
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var cents = (long)decimal.Round(price.Value * 100);

        return await Claimed($"plan:{handle}", async () =>
        {
            if (await FindProductByHandle(handle) != null) throw new BillingException(409, "A plan with this handle already exists.");
            var familyId = await FamilyId(canonical);
            var p = await Write<Product>(
                async () => (await _client.Products.CreateProduct(new ReqProducts.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(), Handle = handle, Description = $"{name.Trim()} ({canonical})",
                            PriceInCents = cents, Interval = 1, IntervalUnit = IntervalUnit.Month
                        }
                    }
                })).Product,
                async () => await FindProductByHandle(handle));
            return new CreatedPlanDto(p.Id ?? 0, p.Handle ?? handle, p.Name ?? name, canonical, p.PriceInCents ?? cents);
        }, "Creation of this plan is already in progress.");
    }

    private async Task<Product?> FindProductByHandle(string handle)
    {
        try { return (await Call(() => _client.Products.ReadProductByHandle(new ReqProducts.ReadProductByHandleRequest { ApiHandle = handle }))).Product; }
        catch (BillingException b) when (b.StatusCode == 404) { return null; }
    }

    private async Task<int> FamilyId(string brand)
    {
        async Task<int?> Find() =>
            (await Call(() => _client.ProductFamilies.ListProductFamilies(new ReqFamilies.ListProductFamiliesRequest())))
                .Select(f => f.ProductFamily).FirstOrDefault(f => f != null && string.Equals(f.Name?.Trim(), brand.Trim(), StringComparison.OrdinalIgnoreCase))?.Id;
        var found = await Find();
        if (found != null) return found.Value;
        try
        {
            return await Claimed($"family:{Slug(brand)}", async () =>
            {
                var f = await Write<ProductFamily>(
                    async () => (await _client.ProductFamilies.CreateProductFamily(new ReqFamilies.CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand, Handle = Slug(brand) } }
                    })).ProductFamily,
                    async () => { var id = await Find(); return id == null ? null : new ProductFamily { Id = id }; });
                return f.Id ?? throw new BillingException(502, "The product family could not be created.");
            }, "family creation in progress");
        }
        catch (BillingException b) when (b.StatusCode == 409)
        {
            return await Find() ?? throw b;
        }
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        using var cts = Bound(ct);
        var cur = currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(cur) || cur.Length != 3) throw new BillingException(400, "currency must be a 3-letter code.");
        if (price == null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (price != decimal.Truncate(price.Value) || price > int.MaxValue) throw new BillingException(400, "Fractional currency prices are not supported; give a whole number.");

        var offered = (await ListOfferedProducts()).FirstOrDefault(p => p.Id == planId) ?? throw new BillingException(404, "Plan not found.");
        var site = await GetSite();
        var allowed = site.NonPrimaryCurrencies ?? new List<string>();
        // When the site lists its non-primary currencies, only those are legal; when the site does not report any,
        // Maxio itself decides and its refusal is forwarded (422).
        if (string.Equals(site.Currency, cur, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, "currency is the site's primary currency; the plan's own price is already in it.");
        if (allowed.Count > 0 && !allowed.Contains(cur, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, "currency must be one of: " + string.Join(", ", allowed));
        var pricePointId = offered.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");

        async Task<ProductPricePoint> Point() =>
            (await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new ReqPricePoints.ReadProductPricePointRequest
            { ProductId = ProductIdModel.Int(planId), PricePointId = PricePointIdModel.Int(pricePointId), CurrencyPrices = true }))).PricePoint;
        CurrencyPrice? Existing(ProductPricePoint pp) =>
            pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));

        var point = await Point();
        if (Existing(point) != null) throw new BillingException(409, "A price in this currency is already defined for the plan.");

        return await Claimed($"currency:{planId}:{cur}", async () =>
        {
            var created = await Write<CurrencyPrice>(
                async () => (await _client.ProductPricePoints.CreateProductCurrencyPrices(new ReqPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice> { new() { Currency = cur, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline } }
                    }
                })).CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase)),
                async () => Existing(await Point()));
            return new CurrencyPriceDto(created.Currency ?? cur, created.Price, created.FormattedPrice);
        }, "A price for this currency is already being set.");
    }

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        using var cts = Bound(ct);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        var sub = await ReadSub(id);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"Subscription is {StateOf(sub)}; only an active or trialing subscription is billed on a schedule.");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new BillingException(400, "date must be in the future.");
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        return await Claimed($"subop:{id}", async () =>
        {
            var result = await Write<Subscription>(
                async () => (await _client.Subscriptions.UpdateSubscription(new ReqSubs.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                })).Subscription,
                async () => { var a = await ReadSub(id); return LocalDate(a) == day ? a : null; });
            if (LocalDate(result) != day) throw new BillingException(502, "The billing date was not applied.");
            return new NextBillingDateDto(id, date!);
        }, "Another change to this subscription is in progress.");
    }

    private static DateOnly? LocalDate(Subscription s) => s.CurrentPeriodEndsAt is { } d ? DateOnly.FromDateTime(d.DateTime) : null;
}
