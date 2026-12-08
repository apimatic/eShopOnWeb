using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice, int? Interval, string? IntervalUnit, int BrandId, string BrandName);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string State, string? PlanHandle, string? PlanName, DateTimeOffset? CurrentPeriodEndsAt, bool CancelAtEndOfPeriod, long BalanceInCents, bool Paid);
public record UsageComponentDto(int ComponentId, string? Name, string? Unit, decimal Quantity, int Records);
public record UsageDto(int SubscriptionId, string Date, decimal TotalQuantity, IReadOnlyList<UsageComponentDto> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

/// <summary>
/// Everything the PublicApi does against Maxio (the billing system of record), through the Maxio SDK.
/// Scoped: one instance per request, sharing one whole-call time budget.
/// </summary>
public class MaxioBilling
{
    public const string FAMILY_HANDLE_PREFIX = "eshop-brand-";
    private const int PLAN_PAGE_SIZE = 200;
    private const int MAX_PAGES = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly IRepository<MaxioClaim> _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IAppLogger<MaxioBilling> _logger;
    private CancellationToken _ct;

    public MaxioBilling(MaxioAdvancedBillingClient client, IRepository<CatalogBrand> brands,
        IRepository<MaxioClaim> claims, UserManager<ApplicationUser> users, IAppLogger<MaxioBilling> logger)
    {
        _client = client;
        _brands = brands;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plumbing

    private CancellationTokenSource Begin(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        _ct = cts.Token;
        return cts;
    }

    private static MaxioApiException Fail(int status, string reason) => new(status, reason);

    /// <summary>Runs one Maxio call; every failure becomes a MaxioApiException with a status and a reason.</summary>
    private async Task<T> Call<T>(string operation, Func<Task<T>> call)
    {
        var box = new MaxioErrorBox();
        MaxioErrorBox.Current.Value = box;
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            _logger.LogWarning($"Maxio {operation}: unreadable success body ({ex.TargetType.Name})");
            throw new MaxioApiException(502, "Maxio answered with a response this service could not read.", ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var reason = Reason(box.Body) ?? $"Maxio refused the request ({status}).";
            _logger.LogWarning($"Maxio {operation}: HTTP {status}: {reason}");
            throw status switch
            {
                404 => new MaxioApiException(404, reason, ex),
                400 or 409 or 422 => new MaxioApiException(422, reason, ex),
                429 => new MaxioApiException(503, "Billing is temporarily unavailable.", ex),
                >= 500 => new MaxioApiException(502, "Billing is temporarily unavailable.", ex),
                _ => new MaxioApiException(502, "Billing is unavailable.", ex),
            };
        }
        catch (SdkTimeoutException ex)
        {
            throw new MaxioApiException(504, "Billing did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new MaxioApiException(502, "Billing is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogWarning("Maxio credentials are missing or were not applied");
            throw new MaxioApiException(502, "Billing is unavailable.", ex);
        }
    }

    /// <summary>
    /// Runs a write. When the connection fails after Maxio may have acted, the outcome is settled by
    /// re-reading with <paramref name="reconcile"/> instead of reporting a failure.
    /// </summary>
    private async Task<T> Write<T>(string operation, Func<Task<T>> write, Func<Task<T?>> reconcile) where T : class
    {
        try
        {
            return await Call(operation, write);
        }
        catch (MaxioApiException ex) when (ex.InnerException is SdkConnectionException)
        {
            T? settled = null;
            try { settled = await reconcile(); } catch (MaxioApiException) { }
            if (settled is not null) return settled;
            throw new MaxioApiException(502, "Billing did not confirm the change; its outcome is unknown. Check the subscription before retrying.", ex);
        }
    }

    private static string? Reason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var parts = new List<string>();
            Collect(doc.RootElement, parts);
            if (parts.Count > 0) return string.Join(" ", parts);
        }
        catch (JsonException) { }
        var text = body.Trim();
        return text.Length > 300 || text.StartsWith('<') ? null : text;
    }

    private static void Collect(JsonElement e, List<string> parts)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String: parts.Add(e.GetString()!); break;
            case JsonValueKind.Array: foreach (var i in e.EnumerateArray()) Collect(i, parts); break;
            case JsonValueKind.Object: foreach (var p in e.EnumerateObject()) Collect(p.Value, parts); break;
        }
    }

    private static string St(MaxioSubscription s) => s.State?.Value ?? string.Empty;

    // ------------------------------------------------------------------ claims (REQUIRED before the Maxio write)

    private async Task<bool> TryClaim(string key)
    {
        try
        {
            await _claims.AddAsync(new MaxioClaim(key), _ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            return false; // the store refused the second claim
        }
    }

    private async Task Complete(string key, string externalId)
    {
        var claim = await _claims.GetByIdAsync(key, _ct);
        if (claim is null) return;
        claim.ExternalId = externalId;
        await _claims.UpdateAsync(claim, _ct);
    }

    private async Task Release(string key)
    {
        var claim = await _claims.GetByIdAsync(key, CancellationToken.None);
        if (claim is not null) await _claims.DeleteAsync(claim, CancellationToken.None);
    }

    // ------------------------------------------------------------------ customers

    private static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw Fail(401, "The token does not identify a user.");

    /// <summary>The caller's Maxio customer id, or null when the caller has no customer yet.</summary>
    private async Task<int?> FindCustomerId(string username)
    {
        var claim = await _claims.GetByIdAsync($"customer:{username}", _ct);
        if (claim?.ExternalId is { } id && int.TryParse(id, out var known)) return known;

        try
        {
            var found = await Call("ReadCustomerByReference", () => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: _ct));
            if (found.Customer.Id is { } cid)
            {
                if (claim is null) await TryClaim($"customer:{username}");
                await Complete($"customer:{username}", cid.ToString(CultureInfo.InvariantCulture));
                return cid;
            }
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404) { }
        return null;
    }

    /// <summary>The caller's Maxio customer id; creates the customer on first use (claim, then SDK call).</summary>
    private async Task<int> EnsureCustomerId(string username)
    {
        if (await FindCustomerId(username) is { } existing) return existing;

        var key = $"customer:{username}";
        if (!await TryClaim(key))
        {
            // someone else is (or was) creating it: use theirs when it is there
            if (await FindCustomerId(username) is { } theirs) return theirs;
            throw Fail(409, "Your billing account is being set up; try again in a moment.");
        }

        var identity = await _users.FindByNameAsync(username) ?? throw Fail(401, "The token's user no longer exists.");
        var email = identity.Email ?? $"{username}@example.invalid";
        var first = email.Split('@')[0];
        try
        {
            var created = await Write("CreateCustomer",
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = username },
                    },
                }, cancellationToken: _ct),
                async () => await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: _ct) is { } r
                    ? new CustomerResponse { Customer = r.Customer }
                    : null);
            var id = created.Customer.Id ?? throw Fail(502, "Billing created the account without an id.");
            await Complete(key, id.ToString(CultureInfo.InvariantCulture));
            return id;
        }
        catch (MaxioApiException)
        {
            await Release(key); // the provider refused or the outcome is unknown: free the claim; the lookup finds a late success
            throw;
        }
    }

    // ------------------------------------------------------------------ offered plans (the one definition of "a plan a shopper can subscribe to")

    private record Offered(Product Product, int BrandId, string BrandName);

    private async Task<(List<Offered> Plans, bool Truncated)> LoadOffered()
    {
        var brands = (await _brands.ListAsync(_ct)).ToDictionary(b => b.Id, b => b.Brand);

        var families = await Call("ListProductFamilies", () => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: _ct));
        var familyBrand = new Dictionary<int, int>();
        foreach (var f in families.Select(x => x.ProductFamily).Where(f => f is { Id: not null, Handle: not null, ArchivedAt: null }))
        {
            if (f!.Handle!.StartsWith(FAMILY_HANDLE_PREFIX, StringComparison.Ordinal)
                && int.TryParse(f.Handle.AsSpan(FAMILY_HANDLE_PREFIX.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var brandId)
                && brands.ContainsKey(brandId))
                familyBrand[f.Id!.Value] = brandId;
        }

        var plans = new List<Offered>();
        var truncated = false;
        for (var page = 1; familyBrand.Count > 0; page++)
        {
            if (page > MAX_PAGES) { truncated = true; break; }
            var p = page;
            var batch = await Call("ListProducts", () => _client.Products.ListProducts(
                new ListProductsRequest { Page = p, PerPage = PLAN_PAGE_SIZE }, cancellationToken: _ct));
            foreach (var product in batch.Select(b => b.Product))
            {
                if (product.ArchivedAt is null && product.ProductFamily?.Id is { } fid && familyBrand.TryGetValue(fid, out var bid))
                    plans.Add(new Offered(product, bid, brands[bid]));
            }
            if (batch.Count < PLAN_PAGE_SIZE) break;
        }
        return (plans, truncated);
    }

    private async Task<Offered> RequireOffered(Func<Offered, bool> match, string what)
    {
        var (plans, truncated) = await LoadOffered();
        var found = plans.FirstOrDefault(match);
        if (found is not null) return found;
        if (truncated) throw Fail(503, "The plan list is too large to check right now.");
        throw Fail(404, $"{what} is not a plan that can be subscribed to.");
    }

    private static PlanDto ToDto(Offered o) => new(
        o.Product.Id ?? 0, o.Product.Handle ?? "", o.Product.Name ?? "", o.Product.Description,
        (o.Product.PriceInCents ?? 0) / 100m, o.Product.Interval, o.Product.IntervalUnit?.Value, o.BrandId, o.BrandName);

    // ------------------------------------------------------------------ 1. plans

    public async Task<PlanListDto> ListPlans(CancellationToken ct)
    {
        using var _ = Begin(ct);
        var (plans, truncated) = await LoadOffered();
        return new PlanListDto(plans.Select(ToDto).OrderBy(p => p.Name).ToList(), truncated);
    }

    // ------------------------------------------------------------------ subscriptions

    private static SubscriptionDto ToDto(MaxioSubscription s)
    {
        // paid = the shopper owes nothing: outstanding balance is zero (or a credit). An unknown balance is never "paid".
        var balance = s.BalanceInCents ?? throw Fail(502, "Billing did not report the subscription's balance.");
        return new SubscriptionDto(s.Id ?? 0, St(s), s.Product?.Handle, s.Product?.Name, s.CurrentPeriodEndsAt,
            s.CancelAtEndOfPeriod ?? false, balance, balance <= 0);
    }

    private async Task<MaxioSubscription> ReadSub(int id)
    {
        var r = await Call("ReadSubscription", () => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct));
        return r.Subscription ?? throw Fail(502, "Billing returned no subscription.");
    }

    /// <summary>Reads a subscription and requires it to belong to the caller; anything else is a 404.</summary>
    private async Task<MaxioSubscription> ReadOwned(int id, ClaimsPrincipal user)
    {
        var customerId = await FindCustomerId(UserName(user));
        var sub = await ReadSubOrNotFound(id);
        if (customerId is null || sub.Customer?.Id != customerId)
            throw Fail(404, "Subscription not found.");
        return sub;
    }

    private async Task<MaxioSubscription> ReadSubOrNotFound(int id)
    {
        try { return await ReadSub(id); }
        catch (MaxioApiException ex) when (ex.StatusCode == 404) { throw Fail(404, "Subscription not found."); }
    }

    public async Task<SubscriptionDto> Subscribe(ClaimsPrincipal user, string? planHandle, CancellationToken ct)
    {
        using var _ = Begin(ct);
        if (string.IsNullOrWhiteSpace(planHandle)) throw Fail(400, "planHandle is required.");
        var username = UserName(user);
        var plan = await RequireOffered(o => string.Equals(o.Product.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase), $"'{planHandle}'");
        var customerId = await EnsureCustomerId(username);

        // No "already subscribed" check: a shopper may hold several subscriptions, even to the same plan.
        var site = await Call("ReadSite", () => _client.Sites.ReadSite(cancellationToken: _ct));
        var collection = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var reference = $"eshop-sub-{Guid.NewGuid():N}";
        var created = await Write("CreateSubscription",
            () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Product.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = collection,
                        Reference = reference,
                    },
                },
            }, cancellationToken: _ct),
            async () =>
            {
                try { return await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: _ct); }
                catch (ApiException) { return null; }
            });
        return ToDto(created.Subscription ?? throw Fail(502, "Billing returned no subscription."));
    }

    public async Task<SubscriptionDto> GetSubscription(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var _ = Begin(ct);
        return ToDto(await ReadOwned(id, user));
    }

    private async Task<SubscriptionDto> Transition(int id, string operation, Func<Task<SubscriptionResponse>> write, Func<MaxioSubscription, bool> expected)
    {
        var response = await Write(operation, write, async () =>
        {
            var again = await ReadSub(id);
            return expected(again) ? new SubscriptionResponse { Subscription = again } : null;
        });
        return ToDto(response.Subscription ?? throw Fail(502, "Billing returned no subscription."));
    }

    public async Task<SubscriptionDto> Pause(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var _ = Begin(ct);
        var sub = await ReadOwned(id, user);
        if (St(sub) is not ("active" or "trialing"))
            throw Fail(409, $"A subscription that is '{St(sub)}' cannot be paused; only active or trialing ones can.");
        if (sub.CurrentPeriodEndsAt is { } ends && ends - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw Fail(409, "A subscription cannot be paused within 24 hours of its next renewal.");
        return await Transition(id, "PauseSubscription",
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct),
            s => St(s) == "on_hold");
    }

    public async Task<SubscriptionDto> Resume(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var _ = Begin(ct);
        var sub = await ReadOwned(id, user);
        if (St(sub) != "on_hold")
            throw Fail(409, $"A subscription that is '{St(sub)}' cannot be resumed; only paused (on hold) ones can.");
        return await Transition(id, "ResumeSubscription",
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct),
            s => St(s) != "on_hold");
    }

    public async Task<SubscriptionDto> Cancel(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var _ = Begin(ct);
        var sub = await ReadOwned(id, user);
        if (St(sub) == "canceled") throw Fail(409, "The subscription is already cancelled.");
        return await Transition(id, "CancelSubscription",
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct),
            s => St(s) == "canceled");
    }

    public async Task<SubscriptionDto> Restart(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var _ = Begin(ct);
        var sub = await ReadOwned(id, user);
        if (St(sub) != "canceled")
            throw Fail(409, $"Only a cancelled subscription can be restarted; this one is '{St(sub)}'.");
        return await Transition(id, "ReactivateSubscription", () => Reactivate(id, resume: true), s => St(s) != "canceled");
    }

    private Task<SubscriptionResponse> Reactivate(int id, bool resume) =>
        _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(resume), PreserveBalance = true },
        }, cancellationToken: _ct);

    public async Task<SubscriptionDto> Switch(ClaimsPrincipal user, int id, string? planHandle, CancellationToken ct)
    {
        using var _ = Begin(ct);
        if (string.IsNullOrWhiteSpace(planHandle)) throw Fail(400, "planHandle is required.");
        var sub = await ReadOwned(id, user);
        var plan = await RequireOffered(o => string.Equals(o.Product.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase), $"'{planHandle}'");
        if (sub.Product?.Id == plan.Product.Id && sub.NextProductId is null)
            throw Fail(409, "The subscription is already on that plan.");

        var handle = plan.Product.Handle;
        Task<SubscriptionResponse> Update() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } },
        }, cancellationToken: _ct);

        bool OnPlan(MaxioSubscription s) => s.Product?.Id == plan.Product.Id;
        var dto = await Transition(id, "UpdateSubscription", Update, OnPlan);

        var after = await ReadSub(id);
        if (!OnPlan(after) || after.NextProductId is not null)
            throw Fail(502, "Billing did not move the subscription to the new plan.");
        return ToDto(after);
    }

    // ------------------------------------------------------------------ 7. usage for a day

    public async Task<UsageDto> Usage(ClaimsPrincipal user, int id, string? date, CancellationToken ct)
    {
        using var _ = Begin(ct);
        if (!TryParseDate(date, out var day)) throw Fail(400, "date is required as YYYY-MM-DD.");
        await ReadOwned(id, user);

        var components = await Call("ListSubscriptionComponents", () => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: _ct));
        var metered = components.Select(c => c.Component)
            .Where(c => c is { ComponentId: not null, ArchivedAt: null } && c.Kind == ComponentKind.MeteredComponent)
            .ToList();

        // since/until are read as midnight, until inclusive: ask for a wider window and keep only the usages
        // whose own (site-local) calendar date is the requested day.
        var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);
        var rows = new List<UsageComponentDto>();
        var truncated = false;
        foreach (var c in metered)
        {
            decimal total = 0;
            var records = 0;
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) { truncated = true; break; }
                var p = page;
                var batch = await Call("ListUsages", () => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = 200,
                }, cancellationToken: _ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is not { } at || at.Date != day.Date) continue;
                    total += Quantity(u.Quantity);
                    records++;
                }
                if (batch.Count < 200) break;
            }
            rows.Add(new UsageComponentDto(c!.ComponentId!.Value, c.Name, c.UnitName, total, records));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), rows.Sum(r => r.Quantity), rows, truncated);
    }

    private static decimal Quantity(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    private static bool TryParseDate(string? text, out DateTime day) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    // ------------------------------------------------------------------ 8. new plans (staff)

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        var slug = string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug;
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, CancellationToken ct)
    {
        using var _ = Begin(ct);
        if (string.IsNullOrWhiteSpace(name) || Slug(name).Length == 0) throw Fail(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw Fail(400, "monthlyPrice is required, not negative, with at most two decimals.");
        if (brandId is null) throw Fail(400, "brandId is required.");
        var brand = await _brands.GetByIdAsync(brandId.Value, _ct) ?? throw Fail(400, $"Brand {brandId} is not in the catalog.");

        var familyId = await EnsureFamily(brand);
        var handle = Slug(name);
        var key = $"plan:{brand.Id}:{handle}";
        if (!await TryClaim(key)) throw Fail(409, $"A plan '{name.Trim()}' already exists for brand '{brand.Brand}'.");
        try
        {
            var created = await Write("CreateProduct",
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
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
                        },
                    },
                }, cancellationToken: _ct),
                async () =>
                {
                    try { return await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: _ct); }
                    catch (ApiException) { return null; }
                });
            var product = created.Product ?? throw Fail(502, "Billing returned no plan.");
            await Complete(key, (product.Id ?? 0).ToString(CultureInfo.InvariantCulture));
            return ToDto(new Offered(product, brand.Id, brand.Brand));
        }
        catch (MaxioApiException)
        {
            await Release(key);
            throw;
        }
    }

    /// <summary>The Maxio product family for a catalog brand; created first when it does not exist yet.</summary>
    private async Task<int> EnsureFamily(CatalogBrand brand)
    {
        var handle = $"{FAMILY_HANDLE_PREFIX}{brand.Id}";
        async Task<int?> Find()
        {
            var all = await Call("ListProductFamilies", () => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: _ct));
            return all.Select(f => f.ProductFamily).FirstOrDefault(f => f is { ArchivedAt: null } && f.Handle == handle)?.Id;
        }

        if (await Find() is { } existing) return existing;

        var key = $"family:{brand.Id}";
        if (!await TryClaim(key))
        {
            if (await Find() is { } theirs) return theirs;
            throw Fail(409, "The brand's plan family is being created; try again in a moment.");
        }
        try
        {
            var created = await Write("CreateProductFamily",
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } },
                }, cancellationToken: _ct),
                async () => await Find() is { } id ? new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id, Handle = handle } } : null);
            var familyId = created.ProductFamily?.Id ?? throw Fail(502, "Billing created the plan family without an id.");
            await Complete(key, familyId.ToString(CultureInfo.InvariantCulture));
            return familyId;
        }
        catch (MaxioApiException)
        {
            await Release(key);
            throw;
        }
    }

    // ------------------------------------------------------------------ 9. price in another currency (staff)

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        using var _ = Begin(ct);
        if (string.IsNullOrWhiteSpace(currency)) throw Fail(400, "currency is required.");
        if (price is null || price < 0) throw Fail(400, "price is required and cannot be negative.");
        var code = currency.Trim().ToUpperInvariant();

        var plan = await RequireOffered(o => o.Product.Id == planId, $"Plan {planId}");
        var site = await Call("ReadSite", () => _client.Sites.ReadSite(cancellationToken: _ct));
        var siteCurrencies = site.Site.NonPrimaryCurrencies ?? [];
        if (!siteCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw Fail(400, $"Currency {code} is not enabled on the billing site (enabled: {(siteCurrencies.Count == 0 ? "none besides the primary" : string.Join(", ", siteCurrencies))}).");

        var pricePointId = plan.Product.DefaultProductPricePointId ?? throw Fail(409, "The plan has no price point to price.");
        var point = await Call("ReadProductPricePoint", () => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = planId,
            PricePointId = pricePointId,
            CurrencyPrices = true,
        }, cancellationToken: _ct));
        if (point.PricePoint?.InitialChargeInCents is > 0 || point.PricePoint?.TrialPriceInCents is > 0)
            throw Fail(400, "Plans with a trial or setup charge cannot be priced in another currency here.");

        async Task<CurrencyPricesResponse?> Reread()
        {
            var again = await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true,
            }, cancellationToken: _ct);
            var prices = again.PricePoint?.CurrencyPrices?.Where(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase)).ToList();
            return prices is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = prices } : null;
        }

        var existing = point.PricePoint?.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase));
        CurrencyPricesResponse result;
        if (existing?.Id is { } existingId)
        {
            result = await Write("UpdateProductCurrencyPrices",
                () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price.Value }] },
                }, cancellationToken: _ct), Reread!);
        }
        else
        {
            if (decimal.Truncate(price.Value) != price.Value)
                throw Fail(400, "A new currency price must be a whole amount.");
            var key = $"currency:{planId}:{code}";
            if (!await TryClaim(key)) throw Fail(409, $"A {code} price for this plan is being set; try again in a moment.");
            try
            {
                result = await Write("CreateProductCurrencyPrices",
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }],
                        },
                    }, cancellationToken: _ct), Reread!);
                await Complete(key, planId.ToString(CultureInfo.InvariantCulture));
            }
            catch (MaxioApiException)
            {
                await Release(key);
                throw;
            }
        }

        var set = result.CurrencyPrices.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase));
        return new CurrencyPriceDto(planId, code, (decimal)(set?.Price ?? (double)price.Value), set?.FormattedPrice);
    }

    // ------------------------------------------------------------------ 10. next billing date (staff)

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        using var _ = Begin(ct);
        if (!TryParseDate(date, out var day)) throw Fail(400, "date is required as YYYY-MM-DD.");
        if (day.Date <= DateTime.UtcNow.Date) throw Fail(400, "date must be in the future.");

        var sub = await ReadSubOrNotFound(id);

        // The subscriber is only billed on that date when the subscription renews at all: bring it to a
        // renewing state first (resume, reactivate, or withdraw a pending end-of-period cancellation).
        switch (St(sub))
        {
            case "active" or "trialing":
                break;
            case "on_hold":
                await Transition(id, "ResumeSubscription",
                    () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct),
                    s => St(s) != "on_hold");
                break;
            case "canceled" or "unpaid" or "trial_ended":
                await Transition(id, "ReactivateSubscription", () => Reactivate(id, resume: false), s => St(s) is "active" or "trialing");
                break;
            default:
                throw Fail(409, $"The next billing date cannot be set while the subscription is '{St(sub)}'.");
        }

        sub = await ReadSub(id);
        if (sub.CancelAtEndOfPeriod == true)
        {
            await Write("CancelDelayedCancellation",
                () => _client.SubscriptionStatus.CancelDelayedCancellation(new CancelDelayedCancellationRequest { SubscriptionId = id }, cancellationToken: _ct),
                async () => (await ReadSub(id)).CancelAtEndOfPeriod != true ? new DelayedCancellationResponse() : null);
            sub = await ReadSub(id);
        }
        if (St(sub) is not ("active" or "trialing"))
            throw Fail(409, $"The subscription is '{St(sub)}' and will not renew, so it cannot be billed on that date.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var noon = new DateTimeOffset(day.Date.AddHours(12), offset);
        await Write("UpdateSubscription",
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = noon } },
            }, cancellationToken: _ct),
            async () =>
            {
                var again = await ReadSub(id);
                return again.CurrentPeriodEndsAt?.Date == day.Date ? new SubscriptionResponse { Subscription = again } : null;
            });

        // The response carries no next_billing_at: current_period_ends_at is what shows the new date.
        var confirmed = await ReadSub(id);
        if (confirmed.CurrentPeriodEndsAt?.Date != day.Date)
            throw Fail(502, "Billing did not apply the new billing date.");
        return ToDto(confirmed);
    }
}
