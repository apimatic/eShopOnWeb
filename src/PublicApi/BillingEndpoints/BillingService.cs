using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Hooks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Cust = MaxioAdvancedBilling.Requests.Customers;
using Comp = MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Fam = MaxioAdvancedBilling.Requests.ProductFamilies;
using Inv = MaxioAdvancedBilling.Requests.Invoices;
using Pp = MaxioAdvancedBilling.Requests.ProductPricePoints;
using Prod = MaxioAdvancedBilling.Requests.Products;
using Subs = MaxioAdvancedBilling.Requests.Subscriptions;
using SubProd = MaxioAdvancedBilling.Requests.SubscriptionProducts;
using SubStat = MaxioAdvancedBilling.Requests.SubscriptionStatus;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Caches the site-level facts (primary/non-primary currencies, invoicing mode).</summary>
public class MaxioSiteCache
{
    private Site? _site;
    private DateTimeOffset _loadedAt;
    public readonly SemaphoreSlim Gate = new(1, 1);

    public Site? Get() => _site is not null && DateTimeOffset.UtcNow - _loadedAt < TimeSpan.FromMinutes(5) ? _site : null;
    public void Set(Site site) { _site = site; _loadedAt = DateTimeOffset.UtcNow; }
}

/// <summary>All Maxio-backed billing behaviour. Every Maxio failure leaves as a <see cref="BillingException"/>.</summary>
public class BillingService
{
    public const string BRAND_TAG = "brand:";
    public const string FAMILY_HANDLE = "eshop-plans";
    private const int MAX_PLAN_PAGES = 50;
    private const int MAX_USAGE_PAGES = 25;
    private const int MAX_INVOICE_PAGES = 10;

    // Serialises first-time customer creation per shopper and plan/price creation per key within this process.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSiteCache _siteCache;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, MaxioSiteCache siteCache,
        IReadRepository<CatalogBrand> brands, UserManager<ApplicationUser> userManager, ILogger<BillingService> logger)
    {
        _client = client;
        _siteCache = siteCache;
        _brands = brands;
        _userManager = userManager;
        _logger = logger;
    }

    // ---------------------------------------------------------------- Maxio call boundary

    private sealed class BodyBox { public string? Value; }

    private async Task<T> Call<T>(string operation, Func<RequestOptions, Task<T>> call, Func<Task<T?>>? reconcile = null)
        where T : class
    {
        var box = new BodyBox();
        var options = new RequestOptions
        {
            Hooks = new[]
            {
                SdkHook.OnResponse(async (res, _, token) =>
                {
                    if (!res.IsSuccessStatusCode)
                    {
                        await res.Content.LoadIntoBufferAsync();
                        box.Value = await res.Content.ReadAsStringAsync(token);
                    }
                })
            }
        };

        try
        {
            return await call(options);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            _logger.LogError(ex, "Maxio {Operation}: unreadable success response", operation);
            return await Unknown(operation, reconcile, ex);
        }
        catch (ApiException ex)
        {
            var (status, message) = Translate((int)ex.StatusCode, box.Value);
            if (status >= 500) _logger.LogError(ex, "Maxio {Operation} failed with HTTP {Status}", operation, (int)ex.StatusCode);
            else _logger.LogWarning("Maxio {Operation} refused: HTTP {Status} {Message}", operation, (int)ex.StatusCode, message);
            throw new BillingException(status, message, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} timed out", operation);
            return await Unknown(operation, reconcile, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} connection failure", operation);
            return await Unknown(operation, reconcile, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: credentials missing or not applicable", operation);
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    private async Task<T> Unknown<T>(string operation, Func<Task<T?>>? reconcile, Exception ex) where T : class
    {
        if (reconcile is not null)
        {
            var settled = await reconcile();
            if (settled is not null) return settled;
        }
        throw new BillingException(reconcile is null ? 502 : 504,
            reconcile is null
                ? "The billing provider did not answer."
                : $"The billing provider did not confirm the {operation} request; its outcome is unknown. Check before retrying.", ex);
    }

    private static (int Status, string Message) Translate(int status, string? body)
    {
        var detail = ExtractReason(body);
        return status switch
        {
            401 or 403 => (502, "The billing provider is unavailable."),
            429 => (503, "The billing provider is busy; try again shortly."),
            404 => (404, detail ?? "Not found."),
            >= 500 => (502, "The billing provider failed to process the request."),
            _ => (status, detail ?? $"The billing provider refused the request (HTTP {status}).")
        };
    }

    private static string? ExtractReason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var parts = new List<string>();
            void Walk(JsonElement e)
            {
                switch (e.ValueKind)
                {
                    case JsonValueKind.String: parts.Add(e.GetString()!); break;
                    case JsonValueKind.Array: foreach (var i in e.EnumerateArray()) Walk(i); break;
                    case JsonValueKind.Object: foreach (var p in e.EnumerateObject()) Walk(p.Value); break;
                }
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                (doc.RootElement.TryGetProperty("errors", out var errs) || doc.RootElement.TryGetProperty("error", out errs)))
                Walk(errs);
            else Walk(doc.RootElement);
            return parts.Count == 0 ? null : string.Join(" ", parts.Distinct());
        }
        catch (JsonException) { return null; }
    }

    private static bool IsNotFound(BillingException ex) => ex.StatusCode == 404;

    private static SemaphoreSlim LockFor(string key) => Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));

    // ---------------------------------------------------------------- site

    private async Task<Site> GetSite(CancellationToken ct)
    {
        var cached = _siteCache.Get();
        if (cached is not null) return cached;
        await _siteCache.Gate.WaitAsync(ct);
        try
        {
            cached = _siteCache.Get();
            if (cached is not null) return cached;
            var res = await Call("ReadSite", ro => _client.Sites.ReadSite(ro, ct));
            var site = res.Site ?? throw new BillingException(502, "The billing provider returned no site.");
            _siteCache.Set(site);
            return site;
        }
        finally { _siteCache.Gate.Release(); }
    }

    // ---------------------------------------------------------------- plans

    private static bool IsShopperPlan(Product p) =>
        p.ArchivedAt is null && p.RequireCreditCard != true && !string.IsNullOrEmpty(p.Handle);

    /// <summary>Non-archived products a shopper can take without card details. Defines the legal set for subscribe/switch.</summary>
    private async Task<(List<Product> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PLAN_PAGES; page++)
        {
            var p = page;
            var batch = await Call("ListProducts", ro => _client.Products.ListProducts(
                new Prod.ListProductsRequest { Page = p, PerPage = 200 }, ro, ct));
            all.AddRange(batch.Select(b => b.Product).Where(IsShopperPlan));
            if (batch.Count < 200) return (all, false);
        }
        return (all, true);
    }

    private async Task<Product> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(422, "A plan handle is required.");
        var (plans, truncated) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated) throw new BillingException(503, "The plan list could not be read completely; try again.");
        throw new BillingException(404, $"Plan '{handle}' is not available for subscription.");
    }

    private async Task<PlanDto> ToPlanDto(Product p, CancellationToken ct)
    {
        int? brandId = null;
        string? brandName = null;
        if (p.AccountingCode is { } code && code.StartsWith(BRAND_TAG, StringComparison.Ordinal)
            && int.TryParse(code.AsSpan(BRAND_TAG.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            brandId = id;
            brandName = (await _brands.GetByIdAsync(id, ct))?.Brand;
        }
        return new PlanDto(p.Id ?? 0, p.Handle, p.Name, p.Description, (p.PriceInCents ?? 0) / 100m, brandId, brandName);
    }

    public async Task<PlanListResponse> ListPlans(CancellationToken ct)
    {
        var (plans, truncated) = await OfferedPlans(ct);
        var dtos = new List<PlanDto>();
        foreach (var p in plans) dtos.Add(await ToPlanDto(p, ct));
        return new PlanListResponse(dtos, truncated);
    }

    // ---------------------------------------------------------------- customers & ownership

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var res = await Call("ReadCustomerByReference", ro => _client.Customers.ReadCustomerByReference(
                new Cust.ReadCustomerByReferenceRequest { Reference = reference }, ro, ct));
            return res.Customer;
        }
        catch (BillingException ex) when (IsNotFound(ex)) { return null; }
    }

    private async Task<Customer> EnsureCustomer(string reference, CancellationToken ct)
    {
        var existing = await FindCustomer(reference, ct);
        if (existing is not null) return existing;

        var gate = LockFor("customer:" + reference);
        await gate.WaitAsync(ct);
        try
        {
            existing = await FindCustomer(reference, ct);
            if (existing is not null) return existing;

            var user = await _userManager.FindByNameAsync(reference);
            var email = user?.Email;
            if (string.IsNullOrWhiteSpace(email))
                email = reference.Contains('@') ? reference : $"{Regex.Replace(reference, "[^A-Za-z0-9._-]", "")}@example.com";
            var first = reference.Contains('@') ? reference[..reference.IndexOf('@')] : reference;
            if (first.Length == 0) first = "Shopper";

            var res = await Call("CreateCustomer", ro => _client.Customers.CreateCustomer(
                new Cust.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = "Shopper",
                            Email = email,
                            Reference = reference
                        }
                    }
                }, ro, ct),
                reconcile: async () => (await FindCustomer(reference, ct)) is { } c ? new CustomerResponse { Customer = c } : null);
            return res.Customer ?? throw new BillingException(502, "The billing provider returned no customer.");
        }
        finally { gate.Release(); }
    }

    private async Task<Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        var res = await Call("ReadSubscription", ro => _client.Subscriptions.ReadSubscription(
            new Subs.ReadSubscriptionRequest { SubscriptionId = id }, ro, ct));
        return res.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    /// <summary>Reads a subscription and proves it belongs to the caller; anything else is a 404 so ids do not leak.</summary>
    private async Task<Subscription> LoadOwned(int id, string user, CancellationToken ct)
    {
        var sub = await ReadSubscription(id, ct);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static bool Is(SubscriptionState? state, params SubscriptionState[] any) =>
        state is not null && any.Any(s => s == state);

    private static SubscriptionDto ToDto(Subscription s, bool? paid = null) =>
        new(s.Id ?? 0, s.State?.ToString(),
            new SubscriptionPlanDto(s.Product?.Id, s.Product?.Handle, s.Product?.Name),
            (s.BalanceInCents ?? 0) / 100m, s.CurrentPeriodEndsAt, s.NextAssessmentAt, paid);

    private static string Describe(SubscriptionState? s) => s?.ToString() ?? "unknown";

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, ct);
        var site = await GetSite(ct);
        var customer = await EnsureCustomer(user, ct);
        var customerId = customer.Id ?? throw new BillingException(502, "The billing provider returned a customer without an id.");

        var started = DateTimeOffset.UtcNow.AddMinutes(-1);
        var res = await Call("CreateSubscription", ro => _client.Subscriptions.CreateSubscription(
            new Subs.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        CustomerId = customerId,
                        ProductHandle = plan.Handle,
                        // no payment method: bill by invoice / remittance
                        PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true
                            ? CollectionMethod.Remittance : CollectionMethod.Invoice
                    }
                }
            }, ro, ct),
            reconcile: async () =>
            {
                var subs = await Call("ListCustomerSubscriptions", ro => _client.Customers.ListCustomerSubscriptions(
                    new Cust.ListCustomerSubscriptionsRequest { CustomerId = customerId }, ro, ct));
                var found = subs.Select(x => x.Subscription)
                    .Where(s => s?.Product?.Handle == plan.Handle && s.CreatedAt >= started
                                && !Is(s.State, SubscriptionState.Canceled))
                    .OrderByDescending(s => s!.CreatedAt).FirstOrDefault();
                return found is null ? null : new SubscriptionResponse { Subscription = found };
            });

        var sub = res.Subscription ?? throw new BillingException(502, "The billing provider returned no subscription.");
        return ToDto(sub);
    }

    // ---------------------------------------------------------------- read page + paid

    public async Task<SubscriptionDto> GetSubscription(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(id, user, ct);
        return ToDto(sub, await IsPaid(sub, ct));
    }

    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is null || sub.BalanceInCents != 0) return false;
        if (Is(sub.State, SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure)) return false;

        foreach (var status in new[] { InvoiceStatus.Open, InvoiceStatus.Pending })
        {
            for (var page = 1; ; page++)
            {
                if (page > MAX_INVOICE_PAGES) return false; // cannot prove nothing is owed
                var p = page;
                var st = status;
                var res = await Call("ListInvoices", ro => _client.Invoices.ListInvoices(
                    new Inv.ListInvoicesRequest { SubscriptionId = sub.Id, Status = st, Page = p, PerPage = 200 }, ro, ct));
                foreach (var inv in res.Invoices)
                {
                    if (inv.SubscriptionId is { } sid && sid != sub.Id) continue;
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                        return false;
                }
                if (res.Invoices.Count < 200) break;
            }
        }
        return true;
    }

    // ---------------------------------------------------------------- state changes

    public async Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(id, user, ct);
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409, $"A subscription in state '{Describe(sub.State)}' cannot be paused.");
        var res = await Call("PauseSubscription", ro => _client.SubscriptionStatus.PauseSubscription(
            new SubStat.PauseSubscriptionRequest { SubscriptionId = id }, ro, ct),
            reconcile: () => Settled(id, ct, SubscriptionState.OnHold));
        return ToDto(res.Subscription ?? await ReadSubscription(id, ct));
    }

    public async Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(id, user, ct);
        if (!Is(sub.State, SubscriptionState.OnHold))
            throw new BillingException(409, $"A subscription in state '{Describe(sub.State)}' cannot be resumed; only paused subscriptions can.");
        var res = await Call("ResumeSubscription", ro => _client.SubscriptionStatus.ResumeSubscription(
            new SubStat.ResumeSubscriptionRequest { SubscriptionId = id }, ro, ct),
            reconcile: () => Settled(id, ct, SubscriptionState.Active, SubscriptionState.Trialing));
        return ToDto(res.Subscription ?? await ReadSubscription(id, ct));
    }

    public async Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(id, user, ct);
        if (Is(sub.State, SubscriptionState.Canceled, SubscriptionState.Expired))
            throw new BillingException(409, "The subscription is already canceled.");
        var res = await Call("CancelSubscription", ro => _client.SubscriptionStatus.CancelSubscription(
            new SubStat.CancelSubscriptionRequest { SubscriptionId = id }, ro, ct),
            reconcile: () => Settled(id, ct, SubscriptionState.Canceled));
        return ToDto(res.Subscription ?? await ReadSubscription(id, ct));
    }

    public async Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(id, user, ct);
        if (!Is(sub.State, SubscriptionState.Canceled))
            throw new BillingException(409, $"Only a canceled subscription can be restarted; this one is '{Describe(sub.State)}'.");
        return await Reactivate(id, ct);
    }

    private async Task<SubscriptionDto> Reactivate(int id, CancellationToken ct)
    {
        // preserve_balance: a restart must not forgive what the shopper still owes
        var res = await Call("ReactivateSubscription", ro => _client.SubscriptionStatus.ReactivateSubscription(
            new SubStat.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, ro, ct),
            reconcile: () => Settled(id, ct, SubscriptionState.Active, SubscriptionState.Trialing));
        return ToDto(res.Subscription ?? await ReadSubscription(id, ct));
    }

    private async Task<SubscriptionResponse?> Settled(int id, CancellationToken ct, params SubscriptionState[] expected)
    {
        var sub = await ReadSubscription(id, ct);
        return Is(sub.State, expected) ? new SubscriptionResponse { Subscription = sub } : null;
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, ct);
        var sub = await LoadOwned(id, user, ct);

        if (sub.Product?.Handle == plan.Handle && !Is(sub.State, SubscriptionState.Canceled))
            throw new BillingException(409, "The subscription is already on that plan.");

        if (Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
        {
            async Task<SubscriptionResponse> Migrate(bool preservePeriod) =>
                await Call("MigrateSubscriptionProduct", ro => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new SubProd.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration
                            {
                                ProductHandle = plan.Handle,
                                PreservePeriod = preservePeriod
                            }
                        }
                    }, ro, ct),
                    reconcile: async () =>
                    {
                        var s = await ReadSubscription(id, ct);
                        return s.Product?.Handle == plan.Handle ? new SubscriptionResponse { Subscription = s } : null;
                    });

            SubscriptionResponse res;
            try { res = await Migrate(true); }
            catch (BillingException ex) when (ex.StatusCode == 422)
            {
                // prorated migration not possible for this subscription: move to the new plan with a fresh period
                _logger.LogInformation("Prorated migration refused for subscription {Id}: {Reason}; retrying with a new period", id, ex.Message);
                res = await Migrate(false);
            }
            return ToDto(res.Subscription ?? await ReadSubscription(id, ct));
        }

        if (Is(sub.State, SubscriptionState.Canceled))
        {
            // A canceled subscription cannot be migrated: change the product in place, then bring it back on the new plan.
            await Call("UpdateSubscription", ro => _client.Subscriptions.UpdateSubscription(
                new Subs.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                }, ro, ct),
                reconcile: async () =>
                {
                    var s = await ReadSubscription(id, ct);
                    return s.Product?.Handle == plan.Handle || s.NextProductHandle == plan.Handle
                        ? new SubscriptionResponse { Subscription = s } : null;
                });
            return await Reactivate(id, ct);
        }

        throw new BillingException(409, $"A subscription in state '{Describe(sub.State)}' cannot be switched to another plan.");
    }

    // ---------------------------------------------------------------- usage for a day

    public static bool TryParseDay(string? text, out DateOnly day) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    public async Task<UsageResponseDto> UsageForDay(string user, int id, string? dateText, CancellationToken ct)
    {
        if (!TryParseDay(dateText, out var day))
            throw new BillingException(400, "'date' must be a calendar day formatted YYYY-MM-DD.");

        var sub = await LoadOwned(id, user, ct);
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var end = start.AddDays(1);

        var comps = await Call("ListSubscriptionComponents", ro => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Comp.ListSubscriptionComponentsRequest { SubscriptionId = id }, ro, ct));

        var result = new List<ComponentUsageDto>();
        var anyTruncated = false;
        foreach (var c in comps.Select(x => x.Component).Where(c => c?.Kind == ComponentKind.MeteredComponent && c.ComponentId is not null))
        {
            var componentId = c!.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            decimal total = 0;
            var truncated = true;
            for (var page = 1; page <= MAX_USAGE_PAGES; page++)
            {
                var p = page;
                var batch = await Call("ListUsages", ro => _client.SubscriptionComponents.ListUsages(
                    new Comp.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(componentId),
                        SinceDate = start,
                        UntilDate = end,
                        Page = p,
                        PerPage = 200
                    }, ro, ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is not { } at) continue;
                    var local = at.ToOffset(offset);
                    if (local < start || local >= end) continue;
                    var q = QuantityText(u.Quantity);
                    if (decimal.TryParse(q, NumberStyles.Number, CultureInfo.InvariantCulture, out var n)) total += n;
                    entries.Add(new UsageEntryDto(u.Id, q, u.Memo, local));
                }
                if (batch.Count < 200) { truncated = false; break; }
            }
            anyTruncated |= truncated;
            result.Add(new ComponentUsageDto(componentId, c.Name, total, entries, truncated));
        }
        return new UsageResponseDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    }

    private static string? QuantityText(Quantity1? q)
    {
        if (q is null) return null;
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    // ---------------------------------------------------------------- admin: plans

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }

    private async Task<CatalogBrand> ResolveBrand(JsonElement brand, CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        CatalogBrand? match = null;
        switch (brand.ValueKind)
        {
            case JsonValueKind.Number when brand.TryGetInt32(out var id):
                match = brands.FirstOrDefault(b => b.Id == id); break;
            case JsonValueKind.String:
                var text = brand.GetString()?.Trim() ?? "";
                match = brands.FirstOrDefault(b => string.Equals(b.Brand, text, StringComparison.OrdinalIgnoreCase));
                if (match is null && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var sid))
                    match = brands.FirstOrDefault(b => b.Id == sid);
                break;
        }
        return match ?? throw new BillingException(422, "'brand' must be the id or name of a brand in the shop's catalog.");
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, JsonElement brandInput, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(422, "'name' is required.");
        if (monthlyPrice is null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(422, "'monthlyPrice' must be a non-negative amount with at most two decimals.");
        var brand = await ResolveBrand(brandInput, ct);
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(422, "'name' must contain letters or digits.");

        var gate = LockFor("plan:" + handle);
        await gate.WaitAsync(ct);
        try
        {
            var exists = true;
            try
            {
                await Call("ReadProductByHandle", ro => _client.Products.ReadProductByHandle(
                    new Prod.ReadProductByHandleRequest { ApiHandle = handle }, ro, ct));
            }
            catch (BillingException ex) when (IsNotFound(ex)) { exists = false; }
            if (exists) throw new BillingException(409, $"A plan with handle '{handle}' already exists.");

            var familyId = await EnsureFamily(ct);
            ProductResponse res;
            try
            {
                res = await Call("CreateProduct", ro => _client.Products.CreateProduct(
                    new Prod.CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Handle = handle,
                                Description = name.Trim(),
                                AccountingCode = BRAND_TAG + brand.Id.ToString(CultureInfo.InvariantCulture),
                                RequireCreditCard = false,
                                PriceInCents = (long)(monthlyPrice.Value * 100m),
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month
                            }
                        }
                    }, ro, ct),
                    reconcile: async () =>
                    {
                        try
                        {
                            return await Call("ReadProductByHandle", ro => _client.Products.ReadProductByHandle(
                                new Prod.ReadProductByHandleRequest { ApiHandle = handle }, ro, ct));
                        }
                        catch (BillingException ex) when (IsNotFound(ex)) { return null; }
                    });
            }
            catch (BillingException ex) when (ex.StatusCode == 422 &&
                ex.Message.Contains("taken", StringComparison.OrdinalIgnoreCase))
            {
                throw new BillingException(409, ex.Message, ex);
            }
            return await ToPlanDto(res.Product, ct);
        }
        finally { gate.Release(); }
    }

    private async Task<int> EnsureFamily(CancellationToken ct)
    {
        var families = await Call("ListProductFamilies", ro => _client.ProductFamilies.ListProductFamilies(
            new Fam.ListProductFamiliesRequest(), ro, ct));
        var found = families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == FAMILY_HANDLE);
        if (found?.Id is { } existing) return existing;

        var created = await Call("CreateProductFamily", ro => _client.ProductFamilies.CreateProductFamily(
            new Fam.CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = "eShop plans", Handle = FAMILY_HANDLE }
                }
            }, ro, ct),
            reconcile: async () =>
            {
                var again = await Call("ListProductFamilies", ro => _client.ProductFamilies.ListProductFamilies(
                    new Fam.ListProductFamiliesRequest(), ro, ct));
                return again.FirstOrDefault(x => x.ProductFamily?.Handle == FAMILY_HANDLE);
            });
        return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing provider returned no product family.");
    }

    // ---------------------------------------------------------------- admin: currency prices

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currencyText, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currencyText) || !Regex.IsMatch(currencyText.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(422, "'currency' must be a three-letter currency code.");
        if (price is null || price < 0)
            throw new BillingException(422, "'price' must be a non-negative amount.");
        var currency = currencyText.Trim().ToUpperInvariant();

        var product = (await Call("ReadProduct", ro => _client.Products.ReadProduct(
            new Prod.ReadProductRequest { ProductId = planId }, ro, ct))).Product;
        if (product.ArchivedAt is not null) throw new BillingException(404, "Plan not found.");
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(409, "The plan has no default price point.");

        var site = await GetSite(ct);
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the shop's primary currency; the plan price already applies.");
        // Whether the currency is enabled on the site is Maxio's call (it refuses with 422 and says why);
        // the cached site data could be stale if an administrator has just enabled one.

        var gate = LockFor($"currency:{planId}:{currency}");
        await gate.WaitAsync(ct);
        try
        {
            Task<ProductPricePointResponse> Read() => Call("ReadProductPricePoint", ro => _client.ProductPricePoints.ReadProductPricePoint(
                new Pp.ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(planId),
                    PricePointId = PricePointIdModel.Int(pricePointId),
                    CurrencyPrices = true
                }, ro, ct));

            CurrencyPrice? Find(ProductPricePointResponse r) => r.PricePoint.CurrencyPrices?
                .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)
                                     && (c.Role is null || c.Role == CurrencyPriceRole.Baseline));

            var existing = Find(await Read());

            if (existing?.Id is { } existingId)
            {
                await Call("UpdateProductCurrencyPrices", ro => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                    new Pp.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price.Value }]
                        }
                    }, ro, ct),
                    reconcile: async () => (decimal?)Find(await Read())?.Price == price.Value ? new CurrencyPricesResponse { CurrencyPrices = [] } : null);
            }
            else
            {
                if (decimal.Truncate(price.Value) != price.Value)
                    throw new BillingException(422, "A new currency price must be a whole amount; set it, then update it to add decimals.");
                await Call("CreateProductCurrencyPrices", ro => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new Pp.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice
                            {
                                Currency = currency,
                                Price = (int)price.Value,
                                Role = CurrencyPriceRole.Baseline
                            }]
                        }
                    }, ro, ct),
                    reconcile: async () => Find(await Read()) is not null ? new CurrencyPricesResponse { CurrencyPrices = [] } : null);
            }

            var after = Find(await Read());
            if (after?.Price is not { } stored)
                throw new BillingException(502, "The billing provider did not report the stored currency price.");
            if ((decimal)stored != price.Value)
                throw new BillingException(409,
                    $"The billing provider holds {stored} {currency} for this plan instead of {price}; the site may derive it from an exchange rate.");
            return new CurrencyPriceDto(planId, currency, (decimal)stored);
        }
        finally { gate.Release(); }
    }

    // ---------------------------------------------------------------- admin: next billing date

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? dateText, CancellationToken ct)
    {
        if (!TryParseDay(dateText, out var day))
            throw new BillingException(400, "'date' must be a calendar day formatted YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(422, "'date' must be in the future.");

        var sub = await ReadSubscription(id, ct);
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409,
                $"A subscription in state '{Describe(sub.State)}' is not billed, so its next billing date cannot be set.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var when = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        await Call("UpdateSubscription", ro => _client.Subscriptions.UpdateSubscription(
            new Subs.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } }
            }, ro, ct),
            reconcile: async () =>
            {
                var s = await ReadSubscription(id, ct);
                return s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.ToOffset(offset).DateTime) == day
                    ? new SubscriptionResponse { Subscription = s } : null;
            });

        var after = await ReadSubscription(id, ct);
        if (after.CurrentPeriodEndsAt is { } ends && DateOnly.FromDateTime(ends.ToOffset(offset).DateTime) != day)
            throw new BillingException(409, $"The billing provider did not apply the date; the subscription is next billed {ends:yyyy-MM-dd}.");
        return ToDto(after);
    }
}
