using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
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

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, string Interval, int? BrandId, string? Brand);
public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, int? PlanId, long BalanceInCents, bool Paid, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt);
public record UsageRecordDto(long? Id, int? ComponentId, string? Memo, decimal Quantity, DateTimeOffset? CreatedAt);
public record UsageDto(int SubscriptionId, string Date, decimal TotalQuantity, IReadOnlyList<UsageRecordDto> Records);

/// <summary>
/// All Maxio calls and the rules around them. Maxio is the system of record: nothing about subscriptions is kept locally.
/// </summary>
public class MaxioService
{
    public const string BRAND_FAMILY_PREFIX = "eshop-brand-";
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 50;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    // In-flight claims: a second identical request while the first is running is refused before reaching Maxio.
    private static readonly ConcurrentDictionary<string, DateTimeOffset> Claims = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioService> _logger;

    public MaxioService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> userManager,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioService> logger)
    {
        _client = client;
        _userManager = userManager;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- claims & error translation

    private static IDisposable Claim(string operation, string key)
    {
        var k = operation + "|" + key;
        if (!Claims.TryAdd(k, DateTimeOffset.UtcNow))
        {
            throw new MaxioException(409, $"Another '{operation}' request for the same target is already in progress.");
        }
        return new Release(k);
    }

    private sealed class Release(string key) : IDisposable
    {
        public void Dispose() => Claims.TryRemove(key, out _);
    }

    private static string RawText(RawError raw)
    {
        var s = raw.ReadAsString();
        return s.Length > 300 ? s[..300] : s;
    }

    private static string? ListReason(ErrorListResponse1? l) => l == null ? null : string.Join("; ", l.Errors);

    private async Task<T> Run<T>(string what, Func<Task<T>> call, Func<ApiException, string?>? reason = null)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            string? detail = reason?.Invoke(ex);
            if (detail == null && ex is ApiException<RawError> raw) detail = RawText(raw.Error);
            var status = (int)ex.StatusCode;
            _logger.LogWarning("Maxio {What} refused with HTTP {Status}: {Detail}", what, status, detail);
            var message = $"Maxio refused to {what} (HTTP {status}){(detail == null ? "" : ": " + detail)}";
            throw status switch
            {
                404 => new MaxioException(404, $"Not found in Maxio while trying to {what}.", ex),
                401 or 403 or 429 => new MaxioException(503, "The billing system is temporarily unavailable.", ex),
                400 => new MaxioException(400, message, ex),
                >= 400 and < 500 => new MaxioException(409, message, ex),
                _ => new MaxioException(502, $"The billing system failed to {what}.", ex)
            };
        }
        catch (SdkException ex) when (ex is SdkConnectionException || ex is AuthSchemeException)
        {
            _logger.LogError(ex, "Maxio {What} failed: no usable response", what);
            throw new MaxioException(502, $"The billing system could not be reached to {what}; the outcome is unknown.", ex);
        }
    }

    private static Func<ApiException, string?> ErrList<TError>(Func<TError, ErrorListResponse1?> read) where TError : ApiError =>
        ex => ex is ApiException<TError> t ? ListReason(read(t.Error)) : null;

    // ---------------------------------------------------------------- plans

    private static int? BrandIdOf(ProductFamily? f)
    {
        var h = f?.Handle;
        if (h != null && h.StartsWith(BRAND_FAMILY_PREFIX, StringComparison.Ordinal) &&
            int.TryParse(h[BRAND_FAMILY_PREFIX.Length..], out var id)) return id;
        return null;
    }

    private static PlanDto ToPlan(Product p, string? brandName) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.PriceInCents ?? 0,
            $"{p.Interval} {p.IntervalUnit}", BrandIdOf(p.ProductFamily), brandName);

    /// <summary>The plans a shopper can subscribe to: every non-archived product of a non-archived family.</summary>
    public async Task<IReadOnlyList<PlanDto>> ListPlans(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);
        var result = new List<PlanDto>();
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) throw new MaxioException(503, "The plan catalogue is too large to list completely.");
            var items = await Run("list plans", () => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct));
            foreach (var pr in items)
            {
                var p = pr.Product;
                if (p.ArchivedAt != null || p.ProductFamily?.ArchivedAt != null) continue;
                var brandId = BrandIdOf(p.ProductFamily);
                result.Add(ToPlan(p, brandId != null && brands.TryGetValue(brandId.Value, out var bn) ? bn : p.ProductFamily?.Name));
            }
            if (items.Count < PAGE_SIZE) break;
        }
        return result;
    }

    private async Task<PlanDto> RequirePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new MaxioException(400, "A plan handle is required.");
        var plan = (await ListPlans(ct)).FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
        return plan ?? throw new MaxioException(404, $"There is no plan '{handle}' available for subscription.");
    }

    // ---------------------------------------------------------------- shopper subscriptions

    private static bool Is(object? value, object expected) =>
        value != null && string.Equals(value.ToString(), expected.ToString(), StringComparison.OrdinalIgnoreCase);

    public async Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken ct)
    {
        var plan = await RequirePlan(planHandle, ct);
        using var _ = Claim("subscribe", userName + "|" + plan.Handle);

        var site = (await Run("read the site", () => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var sub = new CreateSubscription { ProductHandle = plan.Handle, PaymentCollectionMethod = method };
        if (await CustomerExists(userName, ct))
        {
            return await CreateSub(sub with { CustomerReference = userName }, ct);
        }

        using var __ = Claim("customer", userName);
        if (await CustomerExists(userName, ct))
        {
            return await CreateSub(sub with { CustomerReference = userName }, ct);
        }
        var user = await _userManager.FindByNameAsync(userName);
        var email = user?.Email ?? (userName.Contains('@') ? userName : null);
        if (string.IsNullOrWhiteSpace(email)) throw new MaxioException(400, "The signed-in user has no email address, which billing requires.");
        var local = email.Split('@')[0];
        return await CreateSub(sub with
        {
            CustomerAttributes = new CustomerAttributes
            {
                Reference = userName,
                Email = email,
                FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                LastName = "Shopper"
            }
        }, ct);
    }

    private async Task<SubscriptionDto> CreateSub(CreateSubscription sub, CancellationToken ct)
    {
        var resp = await Run("create the subscription", () => _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = sub } },
            NoRetry, ct), ErrList<MaxioAdvancedBilling.Errors.CreateSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null));
        return await ToDto(resp.Subscription, ct);
    }

    private async Task<bool> CustomerExists(string reference, CancellationToken ct)
    {
        try
        {
            await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return true;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (ApiException ex)
        {
            throw new MaxioException(502, "The billing system failed to look up the customer.", ex);
        }
        catch (SdkException ex)
        {
            throw new MaxioException(502, "The billing system could not be reached.", ex);
        }
    }

    /// <summary>Reads a subscription and refuses (404) when it does not belong to the caller.</summary>
    private async Task<Subscription> Owned(string userName, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadSub(subscriptionId, ct);
        if (!string.Equals(sub.Customer?.Reference, userName, StringComparison.OrdinalIgnoreCase))
            throw new MaxioException(404, $"Subscription {subscriptionId} was not found.");
        return sub;
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct) =>
        (await Run("read the subscription", () => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;

    private async Task<bool> IsPaid(Subscription s, CancellationToken ct)
    {
        if ((s.BalanceInCents ?? 0) > 0) return false;
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) throw new MaxioException(503, "Too many invoices to determine payment status.");
            var inv = await Run("list invoices", () => _client.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct));
            foreach (var i in inv.Invoices)
                if (decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            if (inv.Invoices.Count < PAGE_SIZE) return true;
        }
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct) =>
        new(s.Id ?? 0, s.State?.ToString(), s.Product?.Handle, s.Product?.Name, s.Product?.Id,
            s.BalanceInCents ?? 0, await IsPaid(s, ct), s.NextAssessmentAt, s.CanceledAt);

    public async Task<SubscriptionDto> Get(string userName, int id, CancellationToken ct) =>
        await ToDto(await Owned(userName, id, ct), ct);

    public async Task<SubscriptionDto> Pause(string userName, int id, CancellationToken ct)
    {
        var s = await Owned(userName, id, ct);
        if (Is(s.State, SubscriptionState.OnHold)) throw new MaxioException(409, "The subscription is already paused.");
        using var _ = Claim("pause", id.ToString());
        var r = await Run("pause the subscription", () => _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
            ErrList<MaxioAdvancedBilling.Errors.PauseSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null));
        return await ToDto(r.Subscription, ct);
    }

    public async Task<SubscriptionDto> Resume(string userName, int id, CancellationToken ct)
    {
        var s = await Owned(userName, id, ct);
        if (!Is(s.State, SubscriptionState.OnHold)) throw new MaxioException(409, "Only a paused subscription can be resumed.");
        using var _ = Claim("resume", id.ToString());
        var r = await Run("resume the subscription", () => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
            ErrList<MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null));
        return await ToDto(r.Subscription, ct);
    }

    public async Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken ct)
    {
        var s = await Owned(userName, id, ct);
        if (Is(s.State, SubscriptionState.Canceled)) throw new MaxioException(409, "The subscription is already cancelled.");
        using var _ = Claim("cancel", id.ToString());
        var r = await Run("cancel the subscription", () => _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, ct));
        return await ToDto(r.Subscription, ct);
    }

    public async Task<SubscriptionDto> Restart(string userName, int id, CancellationToken ct)
    {
        var s = await Owned(userName, id, ct);
        if (!Is(s.State, SubscriptionState.Canceled)) throw new MaxioException(409, "Only a cancelled subscription can be restarted.");
        using var _ = Claim("restart", id.ToString());
        return await Reactivate(id, ct);
    }

    private async Task<SubscriptionDto> Reactivate(int id, CancellationToken ct)
    {
        var r = await Run("restart the subscription", () => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true }
            }, NoRetry, ct),
            ErrList<MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null));
        return await ToDto(r.Subscription, ct);
    }

    /// <summary>
    /// Switches to another plan from any state. Maxio only migrates active/trialing subscriptions, so a paused one is
    /// resumed first and a cancelled one gets its product changed and is then reactivated on the new plan.
    /// </summary>
    public async Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken ct)
    {
        var s = await Owned(userName, id, ct);
        var plan = await RequirePlan(planHandle, ct);
        if (s.Product?.Id == plan.Id) throw new MaxioException(409, "The subscription is already on that plan.");
        using var _ = Claim("switch", id.ToString());

        if (Is(s.State, SubscriptionState.OnHold))
        {
            await Run("resume the subscription", () => _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
                ErrList<MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null));
            s = await ReadSub(id, ct);
        }

        if (Is(s.State, SubscriptionState.Canceled) || Is(s.State, SubscriptionState.Unpaid) || Is(s.State, SubscriptionState.TrialEnded))
        {
            await Run("change the plan", () => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                }, NoRetry, ct),
                ErrList<MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null));
            return await Reactivate(id, ct);
        }

        var r = await Run("switch the plan", () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
            new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle } }
            }, NoRetry, ct),
            ErrList<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(e => e.TryGetErrorListResponse1(out var l) ? l : null));
        return await ToDto(r.Subscription, ct);
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDto> Usage(string userName, int id, DateOnly day, CancellationToken ct)
    {
        await Owned(userName, id, ct);
        var comps = await Run("list components", () => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var records = new List<UsageRecordDto>();
        foreach (var c in comps.Where(c => Is(c.Component.Kind, ComponentKind.MeteredComponent) && c.Component.ComponentId != null))
        {
            var cid = c.Component.ComponentId!.Value;
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) throw new MaxioException(503, "Too many usage records to read completely.");
                var usages = await Run("list usage", () => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = cid,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PAGE_SIZE
                    }, cancellationToken: ct));
                foreach (var ur in usages)
                {
                    var u = ur.Usage;
                    // the upper bound is inclusive of the next midnight: keep only records created on the chosen day
                    if (u.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    records.Add(new UsageRecordDto(u.Id, u.ComponentId ?? cid, u.Memo, QuantityOf(u.Quantity), u.CreatedAt));
                }
                if (usages.Count < PAGE_SIZE) break;
            }
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd"), records.Sum(r => r.Quantity), records);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff

    public async Task<PlanDto> CreatePlan(string? name, long? monthlyPriceInCents, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioException(400, "A plan name is required.");
        if (monthlyPriceInCents == null || monthlyPriceInCents < 0) throw new MaxioException(400, "A non-negative monthly price (in cents) is required.");
        if (brandId == null) throw new MaxioException(400, "A brand is required.");
        var brand = await _brands.GetByIdAsync(brandId.Value, ct) ?? throw new MaxioException(400, $"Brand {brandId} is not a brand of the shop's catalog.");

        var familyHandle = BRAND_FAMILY_PREFIX + brand.Id;
        using var _ = Claim("plan", familyHandle + "|" + name.Trim().ToLowerInvariant());

        var families = await Run("list product families", () => _client.ProductFamilies.ListProductFamilies(
            new ListProductFamiliesRequest(), cancellationToken: ct));
        var family = families.Select(f => f.ProductFamily).FirstOrDefault(f => f.Handle == familyHandle);
        if (family == null)
        {
            using var __ = Claim("family", familyHandle);
            family = (await Run("create the product family of the brand", () => _client.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle } }
                }, NoRetry, ct),
                ErrList<MaxioAdvancedBilling.Errors.CreateProductFamilyError>(e => e.TryGetErrorListResponse1(out var l) ? l : null))).ProductFamily;
        }
        else if (family.ArchivedAt != null) throw new MaxioException(409, $"The product family of brand '{brand.Brand}' is archived.");

        var handle = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (handle.Length == 0) throw new MaxioException(400, "The plan name must contain letters or digits.");
        var created = await Run("create the plan", () => _client.Products.CreateProduct(
            new CreateProductRequest
            {
                ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Description = name.Trim(),
                        Handle = handle,
                        PriceInCents = monthlyPriceInCents.Value,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month
                    }
                }
            }, NoRetry, ct),
            ErrList<MaxioAdvancedBilling.Errors.CreateProductError>(e => e.TryGetErrorListResponse1(out var l) ? l : null));
        var p = created.Product;
        return new PlanDto(p.Id ?? 0, p.Handle ?? handle, p.Name ?? name, p.PriceInCents ?? 0, "1 month", brand.Id, brand.Brand);
    }

    public async Task<object> AddCurrencyPrice(int planId, string? currency, int? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new MaxioException(400, "A currency is required.");
        if (price == null || price <= 0) throw new MaxioException(400, "A positive price is required.");
        currency = currency.Trim().ToUpperInvariant();

        var product = (await Run("read the plan", () => _client.Products.ReadProduct(
            new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        if (product.DefaultProductPricePointId == null) throw new MaxioException(409, "The plan has no default price point.");

        using var _ = Claim("currency", planId + "|" + currency);
        var resp = await Run("add the currency price", () => _client.ProductPricePoints.CreateProductCurrencyPrices(
            new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = product.DefaultProductPricePointId.Value,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = price.Value, Role = CurrencyPriceRole.Baseline }]
                }
            }, NoRetry, ct), ex => ex is ApiException<MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError> t
                ? (t.Error.TryGetErrorArrayMapResponse1(out var m) ? (m.Errors == null ? null : System.Text.Json.JsonSerializer.Serialize(m.Errors)) : null) : null);
        return new
        {
            planId,
            currencyPrices = resp.CurrencyPrices.Select(c => new { c.Currency, c.Price, c.FormattedPrice, Role = c.Role?.ToString() })
        };
    }

    public async Task<object> SetNextBillingDate(int id, DateOnly date, CancellationToken ct)
    {
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow)) throw new MaxioException(400, "The next billing date must be in the future.");
        var s = await ReadSub(id, ct);
        string[] live = ["active", "trialing", "assessing", "past_due", "soft_failure"];
        if (!live.Contains(s.State?.ToString() ?? "", StringComparer.OrdinalIgnoreCase))
            throw new MaxioException(409, $"A subscription in state '{s.State}' is not billed on a schedule, so its next billing date cannot be set.");

        using var _ = Claim("next-billing-date", id.ToString());
        var at = new DateTimeOffset(date.Year, date.Month, date.Day, 12, 0, 0, TimeSpan.Zero);
        await Run("set the next billing date", () => _client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: ct),
            ErrList<MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null));
        var after = await ReadSub(id, ct);
        return new { subscriptionId = id, requested = date.ToString("yyyy-MM-dd"), nextBillingAt = after.NextAssessmentAt, state = after.State?.ToString() };
    }
}
