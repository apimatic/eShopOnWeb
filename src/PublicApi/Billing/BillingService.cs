using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All subscription billing logic. Maxio is the system of record: nothing is stored locally except
/// short-lived in-flight claims. Failures the app cannot carry out surface as <see cref="BillingException"/>.
/// </summary>
public class BillingService
{
    private const int MAX_PAGES = 50;
    private const int PER_PAGE = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(20);

    private static CollectionMethod? _noCardMethod; // cached for the process: the site architecture does not change

    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingClaimService _claims;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;
    private CancellationTokenSource? _budget;

    public BillingService(MaxioAdvancedBillingClient client, BillingClaimService claims,
        IRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        bool truncated = false;
        for (int page = 1; ; page++)
        {
            if (page > MAX_PAGES)
            {
                truncated = true; // reported on the response, not only logged
                _logger.LogWarning("Plan listing stopped at {Pages} pages", MAX_PAGES);
                break;
            }
            var batch = await Do(t => _client.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: t), ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p.ArchivedAt != null || string.IsNullOrWhiteSpace(p.Handle) || p.Id == null)
                {
                    continue;
                }
                plans.Add(ToPlan(p));
            }
            if (batch.Count < PER_PAGE)
            {
                break;
            }
        }
        return new PlansResponse(plans, truncated);
    }

    private static PlanDto ToPlan(Product p) => new(
        p.Id ?? 0,
        p.Handle ?? string.Empty,
        p.Name ?? string.Empty,
        p.Description,
        (p.PriceInCents ?? 0) / 100m,
        $"{p.Interval ?? 1} {p.IntervalUnit?.Value ?? "month"}",
        p.ProductFamily?.Name);

    /// <summary>A handle is acceptable only when the plan list offers it (same set as GET /api/plans).</summary>
    private async Task<string> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new BillingException(400, "planHandle is required.");
        }
        var offered = await ListPlansAsync(ct);
        var match = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (match != null)
        {
            return match.Handle;
        }
        if (offered.Truncated)
        {
            throw new BillingException(503, "The plan list could not be read completely; try again later.");
        }
        throw new BillingException(400, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ---------------------------------------------------------------- subscribe / read

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        var handle = await RequireOfferedPlanAsync(planHandle, ct);

        // claim -> Maxio call -> release
        await using var claim = await _claims.ClaimAsync($"sub-create:{user}:{handle}", ct);

        int customerId = await EnsureCustomerAsync(user, ct);
        var method = await NoCardCollectionMethodAsync(ct);
        var reference = $"eshop-{Guid.NewGuid():N}";

        var created = await Write(
            t => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                        Reference = reference
                    }
                }
            }, cancellationToken: t),
            // outcome unknown: look the subscription up by the reference we sent
            async t =>
            {
                try
                {
                    var found = await _client.Subscriptions.FindSubscription(
                        new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: t);
                    return found;
                }
                catch (ApiException<FindSubscriptionError>) { return null; }
            },
            ct);

        var sub = created.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
        _logger.LogInformation("Maxio subscription {Id} created for plan {Plan}", sub.Id, handle);
        return ToDto(sub);
    }

    public async Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken ct)
        => ToDto(await GetOwnedAsync(user, id, ct));

    private static SubscriptionDto ToDto(Subscription s)
    {
        long balance = s.BalanceInCents ?? 0;
        return new SubscriptionDto(
            s.Id ?? 0,
            s.State?.Value,
            s.Product?.Handle,
            s.Product?.Name,
            balance,
            Paid: balance <= 0,
            s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            s.CanceledAt);
    }

    /// <summary>Reads the subscription and requires that it belongs to the caller; otherwise 404.</summary>
    private async Task<Subscription> GetOwnedAsync(string user, int id, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(404, "Subscription not found.");
        }
        return sub;
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var resp = await Do(t => _client.Subscriptions.ReadSubscription(
            new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);
        return resp.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    // ---------------------------------------------------------------- lifecycle

    public async Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(user, id, ct);
        if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing))
        {
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' cannot be paused.");
        }
        await using var claim = await _claims.ClaimAsync($"sub-life:{id}", ct);
        var resp = await Write(
            t => _client.SubscriptionStatus.PauseSubscription(
                new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            t => SettleState(id, s => s.State == SubscriptionState.OnHold, t), ct);
        return ToDto(resp.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription."));
    }

    public async Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(user, id, ct);
        if (sub.State != SubscriptionState.OnHold)
        {
            throw new BillingException(409, "Only a paused subscription can be resumed.");
        }
        await using var claim = await _claims.ClaimAsync($"sub-life:{id}", ct);
        var resp = await Write(
            t => _client.SubscriptionStatus.ResumeSubscription(
                new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            t => SettleState(id, s => s.State != SubscriptionState.OnHold, t), ct);
        return ToDto(resp.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription."));
    }

    public async Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(user, id, ct);
        if (sub.State == SubscriptionState.Canceled)
        {
            throw new BillingException(409, "The subscription is already canceled.");
        }
        await using var claim = await _claims.ClaimAsync($"sub-life:{id}", ct);
        var resp = await Write(
            t => _client.SubscriptionStatus.CancelSubscription(
                new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            t => SettleState(id, s => s.State == SubscriptionState.Canceled, t), ct);
        return ToDto(resp.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription."));
    }

    public async Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(user, id, ct);
        if (sub.State != SubscriptionState.Canceled)
        {
            throw new BillingException(409, "Only a canceled subscription can be restarted.");
        }
        await using var claim = await _claims.ClaimAsync($"sub-life:{id}", ct);
        var resp = await Write(
            t => _client.SubscriptionStatus.ReactivateSubscription(
                new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: t),
            t => SettleState(id, s => s.State != SubscriptionState.Canceled, t), ct);
        return ToDto(resp.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription."));
    }

    public async Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct)
    {
        var handle = await RequireOfferedPlanAsync(planHandle, ct);
        var sub = await GetOwnedAsync(user, id, ct);
        if (string.Equals(sub.Product?.Handle, handle, StringComparison.Ordinal))
        {
            throw new BillingException(409, "The subscription is already on that plan.");
        }
        await using var claim = await _claims.ClaimAsync($"sub-life:{id}", ct);

        Task<Subscription?> Settle(CancellationToken t) =>
            SettleSub(id, s => string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal), t);

        SubscriptionResponse resp;
        if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
        {
            resp = await WriteSub(
                t => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle }
                        }
                    }, cancellationToken: t), Settle, ct);
        }
        else
        {
            // Migration is refused for every state but active/trialing; a plain update changes the product at once.
            resp = await WriteSub(
                t => _client.Subscriptions.UpdateSubscription(
                    new Req.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = handle }
                        }
                    }, cancellationToken: t), Settle, ct);
        }
        return ToDto(resp.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription."));
    }

    private async Task<SubscriptionResponse> WriteSub(
        Func<CancellationToken, Task<SubscriptionResponse>> call,
        Func<CancellationToken, Task<Subscription?>> settle, CancellationToken ct)
        => await Write(call, async t =>
        {
            var s = await settle(t);
            return s == null ? null : new SubscriptionResponse { Subscription = s };
        }, ct);

    /// <summary>Re-reads the subscription and returns it when it is in the state the write was meant to produce.</summary>
    private async Task<SubscriptionResponse?> SettleState(int id, Func<Subscription, bool> reached, CancellationToken t)
    {
        var resp = await _client.Subscriptions.ReadSubscription(
            new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
        return resp.Subscription != null && reached(resp.Subscription) ? resp : null;
    }

    private async Task<Subscription?> SettleSub(int id, Func<Subscription, bool> reached, CancellationToken t)
        => (await SettleState(id, reached, t))?.Subscription;

    // ---------------------------------------------------------------- usage

    public async Task<UsageResponse> UsageAsync(string user, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");
        }
        await GetOwnedAsync(user, id, ct);

        var comps = await Do(t => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);

        var metered = comps
            .Select(c => c.Component)
            .Where(c => c != null && c.ComponentId != null && c.ArchivedAt == null
                        && (c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent))
            .ToList();

        bool truncated = false;
        var result = new List<ComponentUsageDto>();
        // widen the window by a day on each side and keep the exact calendar day locally: the provider's
        // since/until dates are midnight-based in the site's time zone.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        foreach (var c in metered)
        {
            var entries = new List<UsageEntryDto>();
            for (int page = 1; ; page++)
            {
                if (page > MAX_PAGES)
                {
                    truncated = true;
                    break;
                }
                var batch = await Do(t => _client.SubscriptionComponents.ListUsages(
                    new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PER_PAGE
                    }, cancellationToken: t), ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt != null && DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) == day)
                    {
                        entries.Add(new UsageEntryDto(u.Id, ParseQuantity(u.Quantity), u.Memo, u.CreatedAt));
                    }
                }
                if (batch.Count < PER_PAGE)
                {
                    break;
                }
            }
            result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.ComponentHandle, c.Name, entries.Sum(e => e.Quantity), entries));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal ParseQuantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null)
        {
            return 0;
        }
        if (q.TryGetInt(out var i))
        {
            return i;
        }
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new BillingException(400, "name is required.");
        }
        if (request.MonthlyPrice is not { } price || price <= 0 || decimal.Round(price, 2) != price)
        {
            throw new BillingException(400, "monthlyPrice must be a positive amount with at most 2 decimals.");
        }
        var brand = await ResolveBrandAsync(request, ct);
        long cents = (long)(price * 100m);

        string familyHandle = $"brand-{brand.Id}";
        string productHandle = Slug($"{brand.Id}-{request.Name}");

        await using var claim = await _claims.ClaimAsync($"plan-create:{brand.Id}:{productHandle}", ct);

        int familyId = await EnsureFamilyAsync(familyHandle, brand.Brand, ct);

        var created = await Write(
            t => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = request.Name.Trim(),
                        Description = string.IsNullOrWhiteSpace(request.Description) ? request.Name.Trim() : request.Description.Trim(),
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = productHandle,
                        RequireCreditCard = false
                    }
                }
            }, cancellationToken: t),
            // outcome unknown: look the product up by the handle we sent
            async t =>
            {
                try
                {
                    return await _client.Products.ReadProductByHandle(
                        new Req.Products.ReadProductByHandleRequest { ApiHandle = productHandle }, cancellationToken: t);
                }
                catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
            },
            ct);

        var product = created.Product ?? throw new BillingException(502, "Billing provider returned no product.");
        _logger.LogInformation("Maxio product {Id} created", product.Id);
        return ToPlan(product);
    }

    private async Task<CatalogBrand> ResolveBrandAsync(CreatePlanRequest request, CancellationToken ct)
    {
        var all = await _brands.ListAsync(ct);
        CatalogBrand? brand = null;
        if (request.BrandId != null)
        {
            brand = all.FirstOrDefault(b => b.Id == request.BrandId);
        }
        else if (!string.IsNullOrWhiteSpace(request.Brand))
        {
            brand = all.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            throw new BillingException(400, "brand is required.");
        }
        return brand ?? throw new BillingException(400, "brand is not one of the brands in the shop's catalog.");
    }

    private async Task<ProductFamily?> FindFamilyAsync(string handle, CancellationToken t)
    {
        var all = await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t);
        return all.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f != null && string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The product family that stands for a catalog brand: found by handle, created when missing.</summary>
    private async Task<int> EnsureFamilyAsync(string handle, string name, CancellationToken ct)
    {
        var existing = await Do(t => FindFamilyAsync(handle, t), ct);
        if (existing?.Id != null)
        {
            return existing.Id.Value;
        }

        var created = await Write(
            t => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = name, Handle = handle }
                }
            }, cancellationToken: t),
            // outcome unknown: look the family up by the handle we sent
            async t => await FindFamilyAsync(handle, t) is { } f ? new ProductFamilyResponse { ProductFamily = f } : null,
            ct);
        return created.ProductFamily?.Id ?? throw new BillingException(502, "Billing provider returned no product family.");
    }

    private static string Slug(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text.Trim().ToLowerInvariant())
        {
            sb.Append(char.IsLetterOrDigit(ch) && ch < 128 ? ch : '-');
        }
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Currency) || request.Currency.Trim().Length != 3)
        {
            throw new BillingException(400, "currency is required (a 3-letter code such as EUR).");
        }
        if (request.Price is not { } price || price <= 0)
        {
            throw new BillingException(400, "price must be a positive amount.");
        }
        var currency = request.Currency.Trim().ToUpperInvariant();

        var product = (await Do(t => _client.Products.ReadProduct(
            new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t), ct)).Product;
        if (product?.DefaultProductPricePointId == null)
        {
            throw new BillingException(404, "Plan not found.");
        }
        int pricePointId = product.DefaultProductPricePointId.Value;

        var site = (await Do(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(409, $"{currency} is the shop's main currency; the plan's own price is used.");
        }

        await using var claim = await _claims.ClaimAsync($"plan-ccy:{planId}:{currency}", ct);

        // find an existing price in that currency on the plan's price point
        CurrencyPrice? existing = await FindCurrencyPriceAsync(planId, pricePointId, currency, ct);
        if (existing?.Id != null)
        {
            await Write(
                t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price }]
                    }
                }, cancellationToken: t),
                async t => await FindCurrencyPriceAsync(planId, pricePointId, currency, t, price) is { } found
                    ? new CurrencyPricesResponse { CurrencyPrices = [found] } : null,
                ct);
        }
        else
        {
            await Write(
                t => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice
                        {
                            Currency = currency,
                            Price = checked((int)decimal.Round(price, MidpointRounding.AwayFromZero)), // create takes whole units; a fraction is set by the update below
                            Role = CurrencyPriceRole.Baseline
                        }]
                    }
                }, cancellationToken: t),
                async t => await FindCurrencyPriceAsync(planId, pricePointId, currency, t) is { } found
                    ? new CurrencyPricesResponse { CurrencyPrices = [found] } : null,
                ct);
        }

        if (existing?.Id == null && price != decimal.Truncate(price))
        {
            // the create call only takes whole units: set the exact amount on the price it just made
            var made = await FindCurrencyPriceAsync(planId, pricePointId, currency, ct);
            if (made?.Id != null)
            {
                await Write(
                    t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = made.Id.Value, Price = (double)price }]
                        }
                    }, cancellationToken: t),
                    async t => await FindCurrencyPriceAsync(planId, pricePointId, currency, t, price) is { } found
                        ? new CurrencyPricesResponse { CurrencyPrices = [found] } : null,
                    ct);
            }
        }

        var stored = await FindCurrencyPriceAsync(planId, pricePointId, currency, ct);
        return new CurrencyPriceDto(planId, currency, (decimal)(stored?.Price ?? (double)price));
    }

    private async Task<CurrencyPrice?> FindCurrencyPriceAsync(int planId, int pricePointId, string currency,
        CancellationToken ct, decimal? mustEqual = null)
    {
        for (int page = 1; page <= MAX_PAGES; page++)
        {
            var resp = await Do(t => _client.ProductPricePoints.ListProductPricePoints(
                new Req.ProductPricePoints.ListProductPricePointsRequest
                {
                    ProductId = planId,
                    CurrencyPrices = true,
                    Page = page,
                    PerPage = 200
                }, cancellationToken: t), ct);
            var point = resp.PricePoints.FirstOrDefault(p => p.Id == pricePointId);
            var price = point?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (price != null)
            {
                return mustEqual == null || (decimal?)price.Price == mustEqual ? price : null;
            }
            if (point != null || resp.PricePoints.Count < 200)
            {
                return null;
            }
        }
        throw new BillingException(503, "The plan's price points could not be read completely; try again later.");
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");
        }
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
        {
            throw new BillingException(400, "date must be in the future.");
        }
        var sub = await ReadSubscriptionAsync(id, ct);
        if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing || sub.State == SubscriptionState.PastDue))
        {
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' is not billed again, so it has no next billing date.");
        }

        // a bare date means noon in the site's time zone; the subscription's own timestamps carry that offset
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, offset);

        await using var claim = await _claims.ClaimAsync($"sub-life:{id}", ct);
        var resp = await WriteSub(
            t => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: t),
            async t => await SettleSub(id, s => (s.NextAssessmentAt ?? s.CurrentPeriodEndsAt)?.Date == day.ToDateTime(TimeOnly.MinValue), t),
            ct);

        var read = (await ReadSubscriptionAsync(id, ct));
        return new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), read.NextAssessmentAt ?? read.CurrentPeriodEndsAt);
    }

    // ---------------------------------------------------------------- customers / site

    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        try
        {
            var found = await Do(t => _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t), ct);
            if (found.Customer.Id is { } existingId)
            {
                return existingId;
            }
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            // first purchase by this shopper: create the customer below
        }

        await using var claim = await _claims.ClaimAsync($"cust-create:{user}", ct);
        string local = user.Contains('@') ? user[..user.IndexOf('@')] : user;
        var created = await Write(
            t => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = local,
                        LastName = "Shopper",
                        Email = user.Contains('@') ? user : $"{user}@example.invalid",
                        Reference = user
                    }
                }
            }, cancellationToken: t),
            // outcome unknown: look the customer up by the reference we sent
            async t =>
            {
                try
                {
                    return await _client.Customers.ReadCustomerByReference(
                        new Req.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t);
                }
                catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
            },
            ct);
        return created.Customer.Id ?? throw new BillingException(502, "Billing provider returned no customer id.");
    }

    /// <summary>Subscribing without card details needs a collection method that needs no card.</summary>
    private async Task<CollectionMethod> NoCardCollectionMethodAsync(CancellationToken ct)
    {
        if (_noCardMethod != null)
        {
            return _noCardMethod;
        }
        var site = (await Do(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        _noCardMethod = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        return _noCardMethod;
    }

    // ---------------------------------------------------------------- Maxio call plumbing

    private CancellationToken Token(CancellationToken ct)
    {
        // one budget for the whole request, shared by every call it makes
        if (_budget == null)
        {
            _budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _budget.CancelAfter(Budget);
        }
        return _budget.Token;
    }

    /// <summary>Runs a Maxio call; every failure becomes a BillingException with a status and a reason.</summary>
    private async Task<T> Do<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct, bool ownToken = false)
    {
        try
        {
            return await call(ownToken ? ct : Token(ct));
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the outcome is unknown (the call may have succeeded); otherwise the provider refused the call
            bool success = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogWarning(ex, "Maxio answered with an unreadable body ({Status})", (int)ex.StatusCode);
            throw new BillingException(502, "The billing provider returned a response that could not be processed.", ex, success);
        }
        catch (ApiException ex)
        {
            throw FromApi(ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing provider did not answer in time.", ex, outcomeUnknown: true);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(503, "The billing provider could not be reached.", ex, outcomeUnknown: true);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The request took too long.", ex, outcomeUnknown: true);
        }
    }

    /// <summary>
    /// Runs a write. When the connection fails after Maxio may have acted, the write's own
    /// <paramref name="settle"/> re-reads Maxio by the reference the write carried; only when that also
    /// finds nothing is the outcome reported as unknown.
    /// </summary>
    private async Task<T> Write<T>(Func<CancellationToken, Task<T>> call,
        Func<CancellationToken, Task<T?>> settle, CancellationToken ct) where T : class
    {
        try
        {
            return await Do(call, ct);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            _logger.LogWarning("Maxio write outcome unknown ({Reason}); re-reading", ex.Message);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(SettleBudget);
            try
            {
                var settled = await Do(settle, cts.Token, ownToken: true);
                if (settled != null)
                {
                    return settled;
                }
            }
            catch (BillingException)
            {
                // could not be re-read either: still unknown
            }
            throw new BillingException(503,
                "The billing provider did not confirm the request. Check the subscription state before trying again.", ex, outcomeUnknown: true);
        }
    }

    private static string? Joined(ErrorListResponse1? l) => l == null ? null : string.Join("; ", l.Errors);

    private static string? Joined(ErrorArrayMapResponse1? m) =>
        m?.Errors == null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private BillingException FromApi(ApiException ex)
    {
        string? detail = ex switch
        {
            ApiException<CreateSubscriptionError> e => Joined(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<UpdateSubscriptionError> e => Joined(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<PauseSubscriptionError> e => Joined(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<ResumeSubscriptionError> e => Joined(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<ReactivateSubscriptionError> e => Joined(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<MigrateSubscriptionProductError> e => Joined(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<CreateProductError> e => Joined(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<CreateProductFamilyError> e => Joined(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<CreateProductCurrencyPricesError> e => Joined(e.Error.TryGetErrorArrayMapResponse1(out var m) ? m : null),
            ApiException<UpdateProductCurrencyPricesError> e => Joined(e.Error.TryGetErrorArrayMapResponse1(out var m) ? m : null),
            _ => null
        };
        int status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio refused a call with HTTP {Status}: {Detail}", status, detail);

        // a handle or reference that is already taken is a conflict, not an invalid request
        if (status == 422 && detail != null && (detail.Contains("must be unique") || detail.Contains("has been taken")))
        {
            status = 409;
        }

        return status switch
        {
            404 => new BillingException(404, "Not found."),
            400 or 409 or 422 => new BillingException(status == 400 ? 422 : status,
                string.IsNullOrWhiteSpace(detail) ? "The billing provider rejected the request." : detail),
            // our credentials or our quota, or the provider itself: the caller did nothing wrong
            429 => new BillingException(503, "The billing provider is busy; try again shortly."),
            _ => new BillingException(502, "The billing provider is unavailable.")
        };
    }
}
