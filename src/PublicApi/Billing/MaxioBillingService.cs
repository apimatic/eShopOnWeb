using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int? Id, string? Handle, string? Name, string? Description, long? PriceInCents, int? Interval, string? IntervalUnit, string? Brand);

public record SubscriptionDto(int? Id, string? State, string? PlanHandle, string? PlanName, bool Paid, long? BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);

public record ComponentUsageDto(int? ComponentId, string? ComponentHandle, string? Name, string? UnitName, decimal TotalQuantity, bool Truncated, IReadOnlyList<UsageEntryDto> Usages);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string Action);

public record NextBillingDateDto(int SubscriptionId, string RequestedDate, DateTimeOffset? CurrentPeriodEndsAt);

/// <summary>
/// All Maxio access for the billing endpoints. Maxio is the system of record: nothing about subscriptions is stored locally.
/// Every Maxio failure leaves this class as a <see cref="BillingException"/> carrying a caller-safe status and reason.
/// </summary>
public class MaxioBillingService
{
    private const string BrandFamilyPrefix = "eshop-brand-";
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    // Serialises concurrent identical subscribe requests inside this process; the provider is re-read inside the lock,
    // so a repeat gets the subscription the first request created.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SubscribeLocks = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> userManager,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _userManager = userManager;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    private static bool IsOffered(Product p) => p.ArchivedAt == null && p.RequireCreditCard != true && p.Handle != null
        && p.ProductFamily?.ArchivedAt == null;

    private async Task<(List<Product> Items, bool Truncated)> ReadAllProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var batch = await Call(() => _client.Products.ListProducts(new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product));
            if (batch.Count < PageSize) return (all, false);
        }
        return (all, true);
    }

    private static PlanDto ToPlan(Product p) => new(p.Id, p.Handle, p.Name, p.Description, p.PriceInCents, p.Interval,
        p.IntervalUnit?.Value, BrandName(p));

    private static string? BrandName(Product p) => p.ProductFamily?.Handle?.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal) == true ? p.ProductFamily.Name : null;

    public async Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken requestAborted)
    {
        using var cts = ReadBudget(requestAborted);
        var (items, truncated) = await ReadAllProductsAsync(cts.Token);
        return (items.Where(IsOffered).Select(ToPlan).ToList(), truncated);
    }

    private async Task<Product> FindOfferedAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (items, _) = await ReadAllProductsAsync(ct);
        var product = items.FirstOrDefault(p => IsOffered(p) && string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        return product ?? throw new BillingException(422, $"'{handle}' is not a plan you can subscribe to. See GET /api/plans.");
    }

    // ---------------------------------------------------------------- subscriptions (shopper)

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle)
    {
        // A write runs on the budget alone: a caller hanging up must not cut it off half way.
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        var plan = await FindOfferedAsync(planHandle, ct);

        var gate = SubscribeLocks.GetOrAdd($"{userName}|{plan.Handle}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var customerId = await EnsureCustomerAsync(userName, ct);

            // One live subscription per shopper per plan: a repeat gets the existing one.
            var existing = await ListCustomerSubscriptionsAsync(customerId, ct);
            var live = existing.FirstOrDefault(s => s.Product?.Handle == plan.Handle && !IsEnded(s));
            if (live != null) return await ToDtoAsync(live, ct);

            var collection = await ReadCollectionMethodAsync(ct);
            var reference = $"eshop:{Guid.NewGuid():N}";
            var response = await Write(() => _client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = collection,
                            Reference = reference
                        }
                    }
                }, NoRetry, ct),
                ErrorListDetail<MaxioAdvancedBilling.Errors.CreateSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
                async () =>
                {
                    // Unknown outcome: the write may have landed; look for the reference we sent.
                    var found = await TryFindByReferenceAsync(reference, ct);
                    return found == null ? null : new SubscriptionResponse { Subscription = found };
                });
            var created = response.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
            return await ToDtoAsync(created, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<SubscriptionDto> GetAsync(string userName, int subscriptionId, CancellationToken requestAborted)
    {
        using var cts = ReadBudget(requestAborted);
        var sub = await LoadOwnedAsync(userName, subscriptionId, cts.Token);
        return await ToDtoAsync(sub, cts.Token);
    }

    public async Task<SubscriptionDto> PauseAsync(string userName, int subscriptionId)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        var sub = await LoadOwnedAsync(userName, subscriptionId, ct);
        if (IsHeld(sub)) return await ToDtoAsync(sub, ct);
        if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing))
            throw new BillingException(409, $"A subscription that is {sub.State?.Value ?? "in an unknown state"} cannot be paused.");
        var result = await Write(() => _client.SubscriptionStatus.PauseSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, ct),
            ErrorListDetail<MaxioAdvancedBilling.Errors.PauseSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
            SettleAsync(subscriptionId, IsHeld, ct));
        return await ToDtoAsync(result.Subscription ?? sub, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string userName, int subscriptionId)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        var sub = await LoadOwnedAsync(userName, subscriptionId, ct);
        if (!IsHeld(sub))
        {
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing) return await ToDtoAsync(sub, ct);
            throw new BillingException(409, $"A subscription that is {sub.State?.Value ?? "in an unknown state"} cannot be resumed.");
        }
        var result = await Write(() => _client.SubscriptionStatus.ResumeSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, ct),
            ErrorListDetail<MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
            SettleAsync(subscriptionId, s => !IsHeld(s), ct));
        return await ToDtoAsync(result.Subscription ?? sub, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        var sub = await LoadOwnedAsync(userName, subscriptionId, ct);
        if (sub.State == SubscriptionState.Canceled) return await ToDtoAsync(sub, ct);
        if (sub.State == SubscriptionState.Expired)
            throw new BillingException(409, "This subscription has already expired and cannot be cancelled.");
        var result = await Write(() => _client.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, ct),
            null,
            SettleAsync(subscriptionId, s => s.State == SubscriptionState.Canceled, ct));
        return await ToDtoAsync(result.Subscription ?? sub, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string userName, int subscriptionId)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        var sub = await LoadOwnedAsync(userName, subscriptionId, ct);
        if (sub.State != SubscriptionState.Canceled && sub.State != SubscriptionState.Unpaid && sub.State != SubscriptionState.TrialEnded)
        {
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing) return await ToDtoAsync(sub, ct);
            throw new BillingException(409, $"A subscription that is {sub.State?.Value ?? "in an unknown state"} cannot be restarted.");
        }
        var result = await Write(() => _client.SubscriptionStatus.ReactivateSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true) }
            }, NoRetry, ct),
            ErrorListDetail<MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
            SettleAsync(subscriptionId, s => s.State != SubscriptionState.Canceled, ct));
        return await ToDtoAsync(result.Subscription ?? sub, ct);
    }

    public async Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        var sub = await LoadOwnedAsync(userName, subscriptionId, ct);
        var plan = await FindOfferedAsync(planHandle, ct);
        if (sub.Product?.Handle == plan.Handle) return await ToDtoAsync(sub, ct);

        Func<Subscription, bool> onTarget = s => s.Product?.Handle == plan.Handle;
        SubscriptionResponse result;
        if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
        {
            result = await Write(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle } }
                }, NoRetry, ct),
                ErrorListDetail<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
                SettleAsync(subscriptionId, onTarget, ct));
        }
        else
        {
            // Migration only accepts active/trialing subscriptions; any other state (including canceled) changes product via update.
            result = await Write(() => _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                }, NoRetry, ct),
                ErrorListDetail<MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
                SettleAsync(subscriptionId, onTarget, ct));
        }

        // Confirm the shopper is on the new plan; the write response is not trusted blindly.
        var after = result.Subscription;
        if (after?.Product?.Handle != plan.Handle)
            after = (await Call(() => _client.Subscriptions.ReadSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct))).Subscription;
        if (after?.Product?.Handle != plan.Handle)
            throw new BillingException(502, "Maxio did not move the subscription to the requested plan.");
        return await ToDtoAsync(after, ct);
    }

    public async Task<UsageDto> UsageAsync(string userName, int subscriptionId, string? dateText, CancellationToken requestAborted)
    {
        if (!DateTime.TryParseExact(dateText ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new BillingException(400, "date is required and must be a real calendar date in the form YYYY-MM-DD.");
        using var cts = ReadBudget(requestAborted);
        var ct = cts.Token;
        await LoadOwnedAsync(userName, subscriptionId, ct);

        var components = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, cancellationToken: ct));
        var result = new List<ComponentUsageDto>();
        foreach (var c in components.Select(x => x.Component).Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt == null && c.ComponentId != null))
        {
            var componentId = c!.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            var truncated = true;
            for (var page = 1; page <= MaxPages; page++)
            {
                var p = page;
                var batch = await Call(() => _client.SubscriptionComponents.ListUsages(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(subscriptionId),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = new DateTimeOffset(date, TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(date.AddDays(1), TimeSpan.Zero),
                    Page = p,
                    PerPage = PageSize
                }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                {
                    // The usage's own offset is the site's time zone; keep only usages recorded on the requested local day.
                    if (u!.CreatedAt is { } at && at.Date != date.Date) continue;
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, QuantityOf(u.Quantity), u.Memo));
                }
                if (batch.Count < PageSize) { truncated = false; break; }
            }
            result.Add(new ComponentUsageDto(c.ComponentId, c.ComponentHandle, c.Name, c.UnitName, entries.Sum(e => e.Quantity), truncated, entries));
        }
        return new UsageDto(subscriptionId, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, int? brandId)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice is required, must not be negative and may have at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(brand) && brandId == null) throw new BillingException(400, "brand is required.");

        var brands = await _brands.ListAsync();
        var match = brandId != null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null)
            throw new BillingException(422, $"'{brand ?? brandId.ToString()}' is not a brand in the catalog. Brands: {string.Join(", ", brands.Select(b => b.Brand))}.");

        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        var familyHandle = BrandFamilyPrefix + match.Id;
        await EnsureFamilyAsync(familyHandle, match.Brand, ct);

        var cents = (long)decimal.Round(monthlyPrice.Value * 100m);
        var handle = $"{Slug(match.Brand)}-{Slug(name)}";
        var existing = await TryReadProductAsync(handle, ct);
        if (existing != null)
        {
            if (existing.PriceInCents == cents && existing.ProductFamily?.Handle == familyHandle) return ToPlan(existing);
            throw new BillingException(409, $"A plan named '{name}' already exists for brand '{match.Brand}'.");
        }

        var created = await Write(() => _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
            {
                ProductFamilyId = $"handle:{familyHandle}",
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
                        RequireCreditCard = false
                    }
                }
            }, NoRetry, ct),
            ErrorListDetail<MaxioAdvancedBilling.Errors.CreateProductError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
            async () => { var p = await TryReadProductAsync(handle, ct); return p == null ? null : new ProductResponse { Product = p }; });
        return ToPlan(created.Product);
    }

    private async Task EnsureFamilyAsync(string handle, string brandName, CancellationToken ct)
    {
        async Task<ProductFamily?> Find()
        {
            var list = await Call(() => _client.ProductFamilies.ListProductFamilies(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return list.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.Handle == handle);
        }
        if (await Find() != null) return;
        try
        {
            await Write(() => _client.ProductFamilies.CreateProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
                }, NoRetry, ct),
                ErrorListDetail<MaxioAdvancedBilling.Errors.CreateProductFamilyError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
                async () => { var f = await Find(); return f == null ? null : new ProductFamilyResponse { ProductFamily = f }; });
        }
        catch (BillingException ex) when (ex.StatusCode == 422)
        {
            // A concurrent request (or an earlier attempt) may have created it already: re-read instead of refusing.
            if (await Find() == null) throw;
        }
    }

    private async Task<Product?> TryReadProductAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await Call(() => _client.Products.ReadProductByHandle(new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct))).Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency is required and must be a 3-letter ISO code.");
        if (price is null || price < 0 || decimal.Round(price.Value, 2) != price)
            throw new BillingException(400, "price is required, must not be negative and may have at most 2 decimals.");
        var code = currency.Trim().ToUpperInvariant();
        var cents = (int)decimal.Round(price.Value * 100m);

        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        var product = (await Call(() => _client.Products.ReadProduct(new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct),
            notFound: $"Plan {planId} does not exist.")).Product;
        if (product.ArchivedAt != null) throw new BillingException(404, $"Plan {planId} does not exist.");
        if (product.DefaultProductPricePointId is not { } pricePointId) throw new BillingException(502, "The plan has no default price point.");

        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the site's own currency; price the plan in another currency.");
        // Whether the site accepts the currency is Maxio's call: its refusal (422) is relayed with its reason.

        ProductPricePoint? point = null;
        var complete = false;
        for (var page = 1; page <= 10 && point == null; page++)
        {
            var pg = page;
            var res = await Call(() => _client.ProductPricePoints.ListProductPricePoints(new MaxioAdvancedBilling.Requests.ProductPricePoints.ListProductPricePointsRequest
            {
                ProductId = ProductIdModel.Int(planId),
                CurrencyPrices = true,
                Page = pg,
                PerPage = PageSize
            }, cancellationToken: ct));
            point = res.PricePoints.FirstOrDefault(p => p.Id == pricePointId);
            if (res.PricePoints.Count < PageSize) { complete = true; break; }
        }
        if (point == null && !complete) throw new BillingException(502, "Maxio price points could not be read completely.");
        var existing = point?.CurrencyPrices?.Where(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Id != null).ToList() ?? new List<CurrencyPrice>();

        if (existing.Count > 0)
        {
            var updates = existing.Select(c => new UpdateCurrencyPrice { Id = c.Id!.Value, Price = (double)price.Value }).ToList();
            await Write(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = updates }
                }, NoRetry, ct),
                e => e is ApiException<MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError> t ? ArrayMapDetail(t.Error.TryGetErrorArrayMapResponse1(out var m) ? m : null) : null);
            return new CurrencyPriceDto(planId, code, price.Value, "updated");
        }

        var roles = new List<CurrencyPriceRole> { CurrencyPriceRole.Baseline };
        if (product.TrialPriceInCents != null) roles.Add(CurrencyPriceRole.Trial);
        if (product.InitialChargeInCents != null) roles.Add(CurrencyPriceRole.Initial);
        await Write(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = roles.Select(r => new CreateProductCurrencyPrice { Currency = code, Price = cents, Role = r }).ToList()
                }
            }, NoRetry, ct),
            e => e is ApiException<MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError> t ? ArrayMapDetail(t.Error.TryGetErrorArrayMapResponse1(out var m) ? m : null) : null);
        return new CurrencyPriceDto(planId, code, price.Value, "created");
    }

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int subscriptionId, string? dateText)
    {
        if (!DateTime.TryParseExact(dateText ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new BillingException(400, "date is required and must be a real calendar date in the form YYYY-MM-DD.");
        if (date.Date <= DateTime.UtcNow.Date) throw new BillingException(400, "date must be in the future.");

        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        var sub = (await Call(() => _client.Subscriptions.ReadSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct),
            notFound: $"Subscription {subscriptionId} does not exist.")).Subscription ?? throw new BillingException(404, $"Subscription {subscriptionId} does not exist.");
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired || IsHeld(sub) || sub.State == SubscriptionState.AwaitingSignup)
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} has no billing date to set.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(date.Year, date.Month, date.Day, 12, 0, 0, offset);
        var result = await Write(() => _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
            }, NoRetry, ct),
            ErrorListDetail<MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
            SettleAsync(subscriptionId, s => s.CurrentPeriodEndsAt?.Date == date.Date, ct));
        var ends = result.Subscription?.CurrentPeriodEndsAt;
        if (ends is { } e2 && e2.Date != date.Date)
            throw new BillingException(502, "Maxio did not apply the requested next billing date.");
        return new NextBillingDateDto(subscriptionId, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ends);
    }

    // ---------------------------------------------------------------- helpers

    private static bool IsHeld(Subscription s) => s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Paused;
    private static bool IsEnded(Subscription s) => s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired;

    private async Task<Subscription> LoadOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var sub = (await Call(() => _client.Subscriptions.ReadSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct),
            notFound: $"Subscription {subscriptionId} does not exist.")).Subscription;
        // Somebody else's subscription answers exactly like one that does not exist.
        if (sub == null || !string.Equals(sub.Customer?.Reference, userName, StringComparison.Ordinal))
            throw new BillingException(404, $"Subscription {subscriptionId} does not exist.");
        return sub;
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        async Task<int?> Read()
        {
            try
            {
                return (await Call(() => _client.Customers.ReadCustomerByReference(new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct))).Customer.Id;
            }
            catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
        }
        var id = await Read();
        if (id != null) return id.Value;

        var user = await _userManager.FindByNameAsync(userName) ?? throw new BillingException(401, "Unknown user.");
        var email = user.Email ?? user.UserName ?? userName;
        var local = email.Split('@')[0];
        try
        {
            var created = await Write(() => _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = userName }
                    }
                }, NoRetry, ct),
                e => e is ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> t && t.Error.TryGetCustomerErrorResponse1(out var c) ? c.Errors?.ToString() : null,
                async () => { var cid = await Read(); return cid == null ? null : new CustomerResponse { Customer = new Customer { Id = cid, Reference = userName } }; });
            return created.Customer.Id ?? throw new BillingException(502, "Maxio returned no customer id.");
        }
        catch (BillingException ex) when (ex.StatusCode == 422)
        {
            // The customer may exist already (earlier attempt, another instance): use it rather than refusing.
            var again = await Read();
            if (again == null) throw;
            return again.Value;
        }
    }

    private async Task<List<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var all = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var batch = await Call(() => _client.Subscriptions.ListSubscriptions(new MaxioAdvancedBilling.Requests.Subscriptions.ListSubscriptionsRequest { CustomerId = customerId, Page = p, PerPage = PageSize }, cancellationToken: ct));
            foreach (var b in batch) if (b.Subscription != null) all.Add(b.Subscription);
            if (batch.Count < PageSize) return all;
        }
        throw new BillingException(502, "Too many subscriptions to read completely.");
    }

    private async Task<Subscription?> TryFindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await Call(() => _client.Subscriptions.FindSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct))).Subscription;
        }
        catch (BillingException) { return null; }
    }

    private async Task<CollectionMethod> ReadCollectionMethodAsync(CancellationToken ct)
    {
        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        return site?.RelationshipInvoicingEnabled switch
        {
            true => CollectionMethod.Remittance,
            false => CollectionMethod.Invoice,
            _ => throw new BillingException(502, "Cannot determine the billing site's invoicing mode.")
        };
    }

    /// <summary>paid = nothing owed: zero balance and no open invoice with an amount due.</summary>
    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.Id is not { } id) throw new BillingException(502, "Maxio returned a subscription without an id.");
        if (sub.BalanceInCents is > 0) return false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var res = await Call(() => _client.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
            {
                SubscriptionId = id,
                Page = p,
                PerPage = PageSize
            }, cancellationToken: ct));
            foreach (var inv in res.Invoices)
            {
                if (inv.Status == InvoiceStatus.Voided || inv.Status == InvoiceStatus.Canceled || inv.Status == InvoiceStatus.Draft) continue;
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            }
            if (res.Invoices.Count < PageSize) return true;
        }
        throw new BillingException(502, "Too many invoices to read completely.");
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
    {
        var paid = await IsPaidAsync(s, ct);
        return new SubscriptionDto(s.Id, s.State?.Value, s.Product?.Handle, s.Product?.Name, paid, s.BalanceInCents, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    private Func<Task<SubscriptionResponse?>> SettleAsync(int subscriptionId, Func<Subscription, bool> done, CancellationToken ct) => async () =>
    {
        var res = await Call(() => _client.Subscriptions.ReadSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct));
        return res.Subscription != null && done(res.Subscription) ? res : null;
    };

    private static string Slug(string s) => Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private static CancellationTokenSource ReadBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static string? ArrayMapDetail(ErrorArrayMapResponse1? m) =>
        m?.Errors == null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {string.Join(' ', FlattenMessages(kv.Value).Distinct())}"));

    private static IEnumerable<string> FlattenMessages(System.Text.Json.JsonElement e) =>
        e.ValueKind == System.Text.Json.JsonValueKind.Array ? e.EnumerateArray().SelectMany(FlattenMessages) : new[] { e.ValueKind == System.Text.Json.JsonValueKind.String ? e.GetString() ?? "" : e.ToString() };

    private static Func<ApiException, string?> ErrorListDetail<TError>(Func<TError, ErrorListResponse1?> read) where TError : ApiError =>
        e => e is ApiException<TError> t && read(t.Error) is { } l ? string.Join("; ", l.Errors) : null;

    private Task<T> Call<T>(Func<Task<T>> call, string? notFound = null) where T : class =>
        Run(call, null, null, notFound);

    /// <summary>A write. If the connection fails after Maxio may have acted, <paramref name="settle"/> re-reads Maxio to decide.</summary>
    private Task<T> Write<T>(Func<Task<T>> call, Func<ApiException, string?>? detail, Func<Task<T?>>? settle = null) where T : class =>
        Run(call, detail, settle, null);

    private async Task<T> Run<T>(Func<Task<T>> call, Func<ApiException, string?>? detail, Func<Task<T?>>? settle, string? notFound) where T : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, ex.Error.ReadAsString(), notFound);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body (HTTP {Status}).", (int)ex.StatusCode);
            throw new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex, detail?.Invoke(ex), notFound);
        }
        catch (SdkConnectionException ex)
        {
            if (settle != null)
            {
                T? settled = null;
                try { settled = await settle(); } catch (Exception inner) { _logger.LogWarning(inner, "Could not settle an unknown Maxio outcome."); }
                if (settled != null) return settled;
            }
            _logger.LogError(ex, "Maxio call failed without a response.");
            throw new BillingException(ex is SdkTimeoutException ? 504 : 502, settle != null
                ? "The billing provider did not confirm the change; its outcome is unknown. Check the subscription before retrying."
                : "The billing provider could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected.");
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    private BillingException Translate(ApiException ex, string? detail, string? notFound)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered HTTP {Status} for {Method} {Uri}", status, ex.Method, ex.RequestUri?.GetLeftPart(UriPartial.Path));
        var reason = ReasonFrom(detail);
        return status switch
        {
            404 => new BillingException(404, notFound ?? "Not found in the billing system.", ex),
            401 or 403 => new BillingException(502, "The billing provider is unavailable.", ex),
            429 => new BillingException(503, "The billing provider is busy; try again shortly.", ex),
            409 => new BillingException(409, reason ?? "The billing system refused the request.", ex),
            >= 400 and < 500 => new BillingException(422, reason ?? "The billing system refused the request.", ex),
            _ => new BillingException(502, "The billing provider failed to process the request.", ex)
        };
    }

    private static string? ReasonFrom(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return null;
        detail = detail.Trim();
        return detail.Length > 400 ? detail[..400] : detail;
    }
}
