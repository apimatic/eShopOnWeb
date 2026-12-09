using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int PlanId, string Handle, string Name, decimal MonthlyPrice, string Brand);

public record SubscriptionDto(
    int SubscriptionId,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    long BalanceInCents,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? UsageId, decimal Quantity, DateTimeOffset? CreatedAt, string? Memo);

public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity, List<UsageEntryDto> Usages);

public record DailyUsageDto(int SubscriptionId, string Date, List<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

/// <summary>
/// Everything the billing endpoints do against Maxio. Maxio is the system of record; the app's own
/// store only holds short claims (<see cref="MaxioClaim"/>) that stop a duplicate write.
/// </summary>
public class MaxioBillingService
{
    private const string CustomerReferencePrefix = "eshop-user:";
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        IReadRepository<CatalogBrand> brands, UserManager<ApplicationUser> users,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct)
    {
        var brandNames = await CurrentBrandsAsync(ct);
        return await ListOfferedAsync(brandNames, ct);
    }

    public async Task<PlanDto> CreatePlanAsync(string name, decimal monthlyPrice, string brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan needs a name.");
        if (name.Trim().Length > 255) throw new BillingException(400, "The plan name is too long.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "A plan needs a brand.");
        var cents = ToCents(monthlyPrice);
        if (cents <= 0) throw new BillingException(400, "The monthly price must be greater than zero.");

        var brands = await CurrentBrandsAsync(ct);
        var catalogBrand = brands.FirstOrDefault(b => string.Equals(b, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand is null)
            throw new BillingException(400,
                $"'{brand}' is not a brand in the catalog. Brands: {string.Join(", ", brands)}.");

        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");

        using var cts = Budget(ct);
        var token = cts.Token;

        // claim the plan handle (persists after success: a handle is created once)
        if (!await TryClaimAsync("plan", handle))
            throw new BillingException(409, $"A plan with handle '{handle}' already exists or is being created.");

        try
        {
            var familyId = await EnsureFamilyAsync(catalogBrand, token);

            var created = await WriteAsync(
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
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: token),
                (CreateProductError e) => ListMsg(e.TryGetErrorListResponse1(out var b), b),
                async () => (await FindProductByHandleAsync(handle, token)) is { } p ? new ProductResponse { Product = p } : null);

            var product = created.Product;
            return ToPlan(product, catalogBrand);
        }
        catch
        {
            await ReleaseAsync("plan", handle);
            throw;
        }
    }

    public async Task<CurrencyPriceDto> CreateCurrencyPriceAsync(int planId, string currency, decimal price, CancellationToken ct)
    {
        currency = (currency ?? string.Empty).Trim().ToUpperInvariant();
        if (currency.Length != 3 || !currency.All(c => c is >= 'A' and <= 'Z'))
            throw new BillingException(400, "The currency must be a 3-letter ISO 4217 code such as EUR.");
        var cents = ToCents(price);
        if (cents <= 0) throw new BillingException(400, "The price must be greater than zero.");

        using var cts = Budget(ct);
        var token = cts.Token;

        var brands = await CurrentBrandsAsync(ct);
        var (offered, truncated) = await ListOfferedAsync(brands, token);
        if (offered.All(p => p.PlanId != planId))
        {
            if (truncated) throw new BillingException(503, "The plan list is too long to verify the plan right now.");
            throw new BillingException(404, "No such plan.");
        }

        var product = (await Read(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: token),
            "plan")).Product;
        var pricePointId = product?.DefaultProductPricePointId
            ?? throw new BillingException(502, "The plan has no default price point in Maxio.");

        // the currency must be one the site defines (Maxio refuses any other)
        var site = (await Read(() => _client.Sites.ReadSite(cancellationToken: token), "site")).Site;
        var allowed = (site.NonPrimaryCurrencies ?? Array.Empty<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.ToUpperInvariant()).Distinct().ToList();
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the site's own currency, the plan is already priced in it.");
        if (!allowed.Contains(currency))
            throw new BillingException(400, allowed.Count == 0
                ? "No other currency is defined for the billing site, so a plan cannot be priced in another one."
                : $"{currency} is not defined for the billing site. Allowed: {string.Join(", ", allowed)}.");

        var claimKey = $"{planId}|{currency}";
        if (!await TryClaimAsync("currency-price", claimKey))
            throw new BillingException(409, $"The plan already has a {currency} price or one is being created.");

        try
        {
            var created = await WriteAsync(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[]
                        {
                            new CreateProductCurrencyPrice
                            {
                                Currency = currency,
                                Price = checked((int)cents),
                                Role = CurrencyPriceRole.Baseline,
                            }
                        }
                    }
                }, cancellationToken: token),
                (CreateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out var b) && b!.Errors is not null
                    ? JsonSerializer.Serialize(b.Errors) : null,
                async () =>
                {
                    var list = await _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
                    {
                        ProductId = ProductIdModel.Int(planId),
                        CurrencyPrices = true,
                    }, cancellationToken: token);
                    var found = list.PricePoints
                        .Where(pp => pp.Id == pricePointId)
                        .SelectMany(pp => pp.CurrencyPrices ?? Array.Empty<CurrencyPrice>())
                        .Where(cp => string.Equals(cp.Currency, currency, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    return found.Count == 0 ? null : new CurrencyPricesResponse { CurrencyPrices = found };
                });

            var cp = created.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                ?? created.CurrencyPrices.FirstOrDefault();
            return new CurrencyPriceDto(planId, currency, price, cp?.FormattedPrice);
        }
        catch
        {
            await ReleaseAsync("currency-price", claimKey);
            throw;
        }
    }

    // ---------------------------------------------------------- subscriptions

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "A plan handle is required.");
        planHandle = planHandle.Trim();

        using var cts = Budget(ct);
        var token = cts.Token;

        await EnsureOfferedAsync(planHandle, token);
        var customerId = await ResolveCustomerAsync(userName, createIfMissing: true, token)
            ?? throw new BillingException(502, "Could not set up the billing customer.");

        var claimKey = $"{userName}|{planHandle}";
        if (!await TryClaimAsync("subscribe", claimKey))
            throw new BillingException(409, "A subscription to this plan is already being created.");

        try
        {
            var reference = "eshop-" + Guid.NewGuid().ToString("N");
            async Task<SubscriptionResponse> Create(CollectionMethod method) => await WriteAsync(
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        }
                    }
                }, cancellationToken: token),
                (CreateSubscriptionError e) => ListMsg(e.TryGetErrorListResponse1(out var b), b),
                async () =>
                {
                    var subs = await _client.Customers.ListCustomerSubscriptions(
                        new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: token);
                    return subs.FirstOrDefault(s => s.Subscription?.Reference == reference);
                });

            SubscriptionResponse response;
            try
            {
                response = await Create(CollectionMethod.Remittance);
            }
            catch (BillingException ex) when (ex.StatusCode == 409 &&
                ex.Message.Contains("collection", StringComparison.OrdinalIgnoreCase))
            {
                response = await Create(CollectionMethod.Invoice);
            }
            return ToDto(response.Subscription ?? throw new BillingException(502, "Maxio returned no subscription."));
        }
        finally
        {
            await ReleaseAsync("subscribe", claimKey);
        }
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var sub = await LoadOwnedAsync(userName, subscriptionId, cts.Token);
        return ToDto(sub);
    }

    public async Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var token = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, token);
        if (sub.State == SubscriptionState.OnHold) throw new BillingException(409, "The subscription is already paused.");
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
            throw new BillingException(409, "A cancelled subscription cannot be paused.");

        var r = await WriteAsync(
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
            (PauseSubscriptionError e) => ListMsg(e.TryGetErrorListResponse1(out var b), b),
            () => ReconcileStateAsync(id, s => s.State == SubscriptionState.OnHold, token));
        return ToDto(r.Subscription!);
    }

    public async Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var token = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, token);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, "Only a paused subscription can be resumed.");

        var r = await WriteAsync(
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
            (ResumeSubscriptionError e) => ListMsg(e.TryGetErrorListResponse1(out var b), b),
            () => ReconcileStateAsync(id, s => s.State != SubscriptionState.OnHold, token));
        return ToDto(r.Subscription!);
    }

    public async Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var token = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, token);
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
            throw new BillingException(409, "The subscription is already cancelled.");

        var r = await WriteAsync(
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
            (CancelSubscriptionError e) => e.TryGetCancelSubscriptionErrorResponse(out var b) ? b!.ToString() : null,
            () => ReconcileStateAsync(id, s => s.State == SubscriptionState.Canceled, token));
        return ToDto(r.Subscription!);
    }

    public async Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var token = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, token);
        if (sub.State != SubscriptionState.Canceled && sub.State != SubscriptionState.Unpaid
            && sub.State != SubscriptionState.TrialEnded && sub.State != SubscriptionState.Expired)
            throw new BillingException(409, "Only a cancelled subscription can be restarted.");

        var r = await WriteAsync(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: token),
            (ReactivateSubscriptionError e) => ListMsg(e.TryGetErrorListResponse1(out var b), b),
            () => ReconcileStateAsync(id, s => s.State != SubscriptionState.Canceled, token));
        return ToDto(r.Subscription!);
    }

    public async Task<SubscriptionDto> SwitchAsync(string userName, int id, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "A plan handle is required.");
        planHandle = planHandle.Trim();

        using var cts = Budget(ct);
        var token = cts.Token;
        await EnsureOfferedAsync(planHandle, token);
        var sub = await LoadOwnedAsync(userName, id, token);
        if (string.Equals(sub.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on that plan.");

        Task<SubscriptionResponse?> Reconcile() => ReconcileStateAsync(id,
            s => string.Equals(s.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase), token);

        SubscriptionResponse r;
        if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
        {
            r = await WriteAsync(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                    }
                }, cancellationToken: token),
                (MigrateSubscriptionProductError e) => ListMsg(e.TryGetErrorListResponse1(out var b), b),
                Reconcile);
        }
        else
        {
            // migrate only accepts active/trialing subscriptions; any other state (cancelled, on hold, ...)
            // takes the product change through a plain subscription update, which changes it at once.
            r = await WriteAsync(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = planHandle }
                    }
                }, cancellationToken: token),
                (UpdateSubscriptionError e) => ListMsg(e.TryGetErrorListResponse1(out var b), b),
                Reconcile);
        }

        // a 2xx does not prove the plan changed (e.g. a delayed change): read it back
        var after = r.Subscription;
        if (!string.Equals(after?.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
        {
            after = (await Read(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                "subscription")).Subscription;
        }
        if (!string.Equals(after?.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(502, "Maxio accepted the change but the subscription is not on the new plan.");
        return ToDto(after!);
    }

    public async Task<DailyUsageDto> GetUsageAsync(string userName, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "The date query parameter is required, as YYYY-MM-DD.");

        using var cts = Budget(ct);
        var token = cts.Token;
        await LoadOwnedAsync(userName, id, token);

        var components = await Read(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token), "subscription components");

        var result = new List<ComponentUsageDto>();
        var truncated = false;
        // The site's time zone is not known to the app: ask for a window two days wide around the day
        // and keep only the usages whose own calendar date (in the offset Maxio returns) is the day asked for.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        foreach (var c in components.Select(x => x.Component)
                     .Where(x => x is { ComponentId: not null } && x.Kind == ComponentKind.MeteredComponent && x.ArchivedAt is null))
        {
            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var batch = await Read(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: token), "usage");

                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt is null) continue;
                    if (DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.Id, QuantityOf(u.Quantity), u.CreatedAt, u.Memo));
                }
                if (batch.Count < PageSize) break;
            }
            result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries));
        }
        return new DailyUsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "The date must be a real calendar date, as YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "The next billing date must be in the future.");

        using var cts = Budget(ct);
        var token = cts.Token;

        var current = (await Read(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
            "subscription")).Subscription ?? throw new BillingException(404, "No such subscription.");
        if (current.State == SubscriptionState.Canceled || current.State == SubscriptionState.Expired)
            throw new BillingException(409, "A cancelled subscription is not billed; restart it first.");

        // noon, as Maxio itself does for a bare date
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

        bool OnDay(Subscription s) => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == day;

        var r = await WriteAsync(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: token),
            (UpdateSubscriptionError e) => ListMsg(e.TryGetErrorListResponse1(out var b), b),
            () => ReconcileStateAsync(id, OnDay, token));

        // the update response has no next_billing_at: current_period_ends_at shows it
        var after = r.Subscription;
        if (after is null || !OnDay(after))
        {
            after = (await Read(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                "subscription")).Subscription;
        }
        if (after is null || !OnDay(after))
            throw new BillingException(502, "Maxio accepted the request but the next billing date did not change.");
        return ToDto(after);
    }

    // ---------------------------------------------------------------- helpers

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private static string CustomerReference(string userName) => CustomerReferencePrefix + userName;

    private static string? ListMsg(bool ok, ErrorListResponse1? body) => ok && body is not null ? string.Join("; ", body.Errors) : null;

    private static long ToCents(decimal amount)
    {
        var cents = Math.Round(amount * 100m, 0, MidpointRounding.AwayFromZero);
        if (cents > int.MaxValue) throw new BillingException(400, "The amount is too large.");
        return (long)cents;
    }

    private static string Slug(string value)
    {
        var sb = new StringBuilder();
        var lastDash = true;
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') { sb.Append(ch); lastDash = false; }
            else if (!lastDash) { sb.Append('-'); lastDash = true; }
        }
        return sb.ToString().Trim('-');
    }

    private static string FamilyHandle(string brand) => "brand-" + Slug(brand);

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    private SubscriptionDto ToDto(Subscription s)
    {
        // balance_in_cents is what the shopper still owes on this subscription; unknown is not "nothing owed"
        var balance = s.BalanceInCents ?? throw new BillingException(502, "Maxio did not report the subscription's balance.");
        return new SubscriptionDto(
            s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name,
            Paid: balance <= 0, BalanceInCents: balance, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    private static PlanDto ToPlan(Product p, string brand) =>
        new(p.Id ?? 0, p.Handle ?? string.Empty, p.Name ?? string.Empty, (p.PriceInCents ?? 0) / 100m, brand);

    private async Task<List<string>> CurrentBrandsAsync(CancellationToken ct) =>
        (await _brands.ListAsync(ct)).Select(b => b.Brand).ToList();

    private async Task<(IReadOnlyList<PlanDto>, bool)> ListOfferedAsync(List<string> brands, CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var batch = await Read(() => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct), "plans");
            foreach (var p in batch.Select(b => b.Product))
            {
                if (p is null || p.ArchivedAt is not null || p.Id is null || string.IsNullOrEmpty(p.Handle)) continue;
                var brand = brands.FirstOrDefault(b =>
                    string.Equals(p.ProductFamily?.Handle, FamilyHandle(b), StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.ProductFamily?.Name, b, StringComparison.OrdinalIgnoreCase));
                if (brand is null) continue;
                plans.Add(ToPlan(p, brand));
            }
            if (batch.Count < PageSize) break;
        }
        return (plans, truncated);
    }

    /// <summary>The cross-operation invariant: a handle accepted for a write must be one the plan list offers.</summary>
    private async Task EnsureOfferedAsync(string handle, CancellationToken ct)
    {
        var (offered, truncated) = await ListOfferedAsync(await CurrentBrandsAsync(ct), ct);
        if (offered.Any(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase))) return;
        if (truncated) throw new BillingException(503, "The plan list is too long to verify the plan right now.");
        throw new BillingException(400, $"'{handle}' is not a plan on offer.");
    }

    private async Task<int> EnsureFamilyAsync(string brand, CancellationToken ct)
    {
        var handle = FamilyHandle(brand);
        var families = await Read(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct), "product families");
        var existing = families.Select(f => f.ProductFamily).FirstOrDefault(f => f is { Id: not null, ArchivedAt: null } &&
            (string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase) || string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase)));
        if (existing?.Id is { } id) return id;

        var created = await WriteAsync(
            () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand, Handle = handle, Description = $"Plans for the {brand} brand" } }
            }, cancellationToken: ct),
            (CreateProductFamilyError e) => ListMsg(e.TryGetErrorListResponse1(out var b), b),
            async () =>
            {
                var again = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
                return again.FirstOrDefault(f => string.Equals(f.ProductFamily?.Handle, handle, StringComparison.OrdinalIgnoreCase));
            });
        return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio created the product family but returned no id.");
    }

    private async Task<Product?> FindProductByHandleAsync(string handle, CancellationToken ct)
    {
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            var hit = batch.Select(b => b.Product).FirstOrDefault(p => string.Equals(p?.Handle, handle, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
            if (batch.Count < PageSize) break;
        }
        return null;
    }

    private async Task<SubscriptionResponse?> ReconcileStateAsync(int id, Func<Subscription, bool> landed, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription is { } s && landed(s) ? r : null;
    }

    private async Task<Subscription> LoadOwnedAsync(string userName, int id, CancellationToken ct)
    {
        var sub = (await Read(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            "subscription", notFoundMessage: "No such subscription.")).Subscription;
        // someone else's subscription answers exactly like a missing one
        if (sub is null || sub.Customer?.Reference is null
            || !string.Equals(sub.Customer.Reference, CustomerReference(userName), StringComparison.Ordinal))
            throw new BillingException(404, "No such subscription.");
        return sub;
    }

    /// <summary>The Maxio customer id for this shopper; the customer is found by reference, created on first subscribe.</summary>
    private async Task<int?> ResolveCustomerAsync(string userName, bool createIfMissing, CancellationToken ct)
    {
        var reference = CustomerReference(userName);

        async Task<int?> Find()
        {
            try
            {
                var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
                return r.Customer.Id;
            }
            catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
            {
                return null;
            }
        }

        var found = await Guard(Find, "customer");
        if (found is not null || !createIfMissing) return found;

        if (!await TryClaimAsync("customer", userName))
        {
            // another request is creating this customer right now: give it a moment, then use what it made
            await Task.Delay(1500, ct);
            return await Guard(Find, "customer")
                ?? throw new BillingException(409, "Your billing account is being set up; retry in a moment.");
        }

        try
        {
            var user = await _users.FindByNameAsync(userName);
            var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : (userName.Contains('@') ? userName : $"{Slug(userName)}@example.com");
            var local = userName.Split('@')[0];
            var created = await WriteAsync(
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Customer",
                            Email = email!,
                            Reference = reference,
                        }
                    }
                }, cancellationToken: ct),
                (CreateCustomerError e) => e.TryGetCustomerErrorResponse1(out var b) ? JsonSerializer.Serialize(b) : null,
                async () =>
                {
                    var id = await Find();
                    return id is null ? null : new CustomerResponse { Customer = new Customer { Id = id, Reference = reference } };
                });
            return created.Customer.Id;
        }
        finally
        {
            await ReleaseAsync("customer", userName);
        }
    }

    // ------------------------------------------------------------ claims

    private async Task<bool> TryClaimAsync(string kind, string key)
    {
        var claim = new MaxioClaim { Kind = kind, Key = key, CreatedAt = DateTimeOffset.UtcNow };
        _db.MaxioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            // the store refused the second claim for the same primary key (the in-memory store
            // raises an ArgumentException for it). Only a row that really exists counts as a refusal.
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.MaxioClaims.AsNoTracking().AnyAsync(c => c.Kind == kind && c.Key == key))
                return false;
            throw;
        }
    }

    private async Task ReleaseAsync(string kind, string key)
    {
        try
        {
            var row = await _db.MaxioClaims.FindAsync(kind, key);
            if (row is not null)
            {
                _db.MaxioClaims.Remove(row);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release Maxio claim {Kind}", kind);
        }
    }

    // -------------------------------------------- Maxio call boundary (one ladder)

    private Task<T> Read<T>(Func<Task<T>> call, string what, string? notFoundMessage = null) =>
        Guard(call, what, notFoundMessage);

    private async Task<T> Guard<T>(Func<Task<T>> call, string what, string? notFoundMessage = null)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw Map((int)ex.StatusCode, SafeRaw(ex.Error), what, ex, notFoundMessage);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            throw Map((int)ex.StatusCode, null, what, ex, notFoundMessage);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable response for {What}", what);
            throw new BillingException(502, $"Maxio returned a response the app could not read ({what}).", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out for {What}", what);
            throw new BillingException(504, $"Maxio did not answer in time ({what}).", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable for {What}", what);
            throw new BillingException(502, $"Maxio could not be reached ({what}).", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials unusable");
            throw new BillingException(502, "Billing is temporarily unavailable.", ex);
        }
    }

    /// <summary>
    /// A write. Case-A errors are read through <paramref name="describe"/>; when the connection fails
    /// after Maxio may have acted, <paramref name="reconcile"/> re-reads Maxio to settle the outcome.
    /// </summary>
    private async Task<T> WriteAsync<T, TErr>(Func<Task<T>> call, Func<TErr, string?> describe, Func<Task<T?>> reconcile)
        where T : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            string? detail = null;
            try { detail = describe(ex.Error); } catch (Exception) { /* detail is best effort */ }
            throw Map((int)ex.StatusCode, detail, "write", ex, null);
        }
        catch (Exception ex) when (ex is SdkTimeoutException or SdkConnectionException)
        {
            _logger.LogWarning(ex, "Maxio write outcome unknown; re-reading");
            T? settled = null;
            try { settled = await reconcile(); }
            catch (Exception rex) { _logger.LogError(rex, "Re-read after an unknown write outcome failed"); }
            if (settled is not null) return settled;
            throw new BillingException(504, "Maxio did not confirm the change. Check the subscription before trying again.", ex);
        }
        catch (ApiException ex) when (ex.StatusCode >= System.Net.HttpStatusCode.InternalServerError)
        {
            T? settled = null;
            try { settled = await reconcile(); } catch (Exception) { /* fall through */ }
            if (settled is not null) return settled;
            throw Map((int)ex.StatusCode, null, "write", ex, null);
        }
        catch (ApiException<RawError> ex)
        {
            throw Map((int)ex.StatusCode, SafeRaw(ex.Error), "write", ex, null);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            throw Map((int)ex.StatusCode, null, "write", ex, null);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable response to a write (HTTP {Status})", (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new BillingException(502, "Maxio answered, but the app could not read the result; check before retrying.", ex);
            throw Map((int)ex.StatusCode, null, "write", ex, null);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials unusable");
            throw new BillingException(502, "Billing is temporarily unavailable.", ex);
        }
    }

    private static string? SafeRaw(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            if (string.IsNullOrWhiteSpace(text)) return null;
            return text.Length > 300 ? text[..300] : text;
        }
        catch (Exception) { return null; }
    }

    private BillingException Map(int status, string? detail, string what, Exception inner, string? notFoundMessage)
    {
        _logger.LogWarning("Maxio answered {Status} for {What}: {Detail}", status, what, detail);
        return status switch
        {
            404 => new BillingException(404, notFoundMessage ?? $"Maxio has no such {what}.", inner),
            422 or 400 or 409 => new BillingException(409, string.IsNullOrWhiteSpace(detail) ? $"Maxio refused the request ({what})." : $"Maxio refused the request: {detail}", inner),
            // our own credentials or quota: the shopper cannot fix these
            401 or 403 => new BillingException(502, "Billing is temporarily unavailable.", inner),
            429 => new BillingException(503, "Billing is busy; try again shortly.", inner),
            _ => new BillingException(502, $"Maxio failed to handle the request ({what}).", inner),
        };
    }
}
