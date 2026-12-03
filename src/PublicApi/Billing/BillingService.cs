using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All subscription billing logic. Maxio is the system of record; this class only calls it through the SDK.
/// </summary>
public class BillingService
{
    private const int MaxPages = 50;
    private const int PerPage = 200;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(5);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient maxio, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<(List<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        return await ReadOfferedAsync(cts.Token);
    }

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;

        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");
        if (request.MonthlyPrice <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        var cents = decimal.Round(request.MonthlyPrice * 100m, 0, MidpointRounding.AwayFromZero);
        if (cents <= 0 || cents > int.MaxValue) throw new BillingException(400, "monthlyPrice is out of range.");

        var catalogBrands = await _brands.ListAsync(ct);
        var brand = catalogBrands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null)
        {
            throw new BillingException(400, $"brand '{request.Brand}' is not a brand in the catalog.");
        }

        var name = request.Name!.Trim();
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        // The plan handle must be new.
        var taken = await FindProductByHandleAsync(handle, ct);
        if (taken != null) throw new BillingException(409, $"A plan with handle '{handle}' already exists.");

        var familyId = await EnsureFamilyAsync(brand.Brand, ct);

        await using var lease = await ClaimAsync($"plan:{handle}", "A plan with this name is already being created.", ct);
        var body = new CreateOrUpdateProductRequest
        {
            Product = new CreateOrUpdateProduct
            {
                Name = name,
                Description = name,
                PriceInCents = (long)cents,
                Interval = 1,
                IntervalUnit = IntervalUnit.Month,
                Handle = handle,
            }
        };
        var created = await WriteAsync(
            c => _maxio.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest { ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture), Body = body }, cancellationToken: c),
            (CreateProductError e) => ErrList(e.TryGetErrorListResponse1(out var l) ? l : null),
            // unknown outcome: re-read by the handle we sent
            c => FindProductByHandleAsync(handle, c),
            "create plan", ct);
        return ToPlan(created.Product, brand.Brand);
    }

    private async Task<ProductResponse?> FindProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return await RunAsync<ProductResponse?, RawError>(
                c => _maxio.Products.ReadProductByHandle(new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c)!,
                e => RawText(e), null, "read plan", ct, null);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<CurrencyPriceResponse> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;

        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (currency == null || !Regex.IsMatch(currency, "^[A-Z]{3}$")) throw new BillingException(400, "currency must be a 3-letter ISO 4217 code.");
        if (request.Price <= 0 || request.Price != decimal.Truncate(request.Price) || request.Price > int.MaxValue)
        {
            throw new BillingException(400, "price must be a positive whole number of currency units.");
        }

        var product = await ReadAsync(
            c => _maxio.Products.ReadProduct(new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: c),
            (RawError e) => RawText(e), "read plan", ct, notFound: "Plan not found.");
        var pricePointId = product.Product.DefaultProductPricePointId;
        if (pricePointId == null) throw new BillingException(409, "The plan has no default price point to attach a currency price to.");

        await using var lease = await ClaimAsync($"currency:{pricePointId}:{currency}", "A price in this currency is already being added.", ct);
        var created = await WriteAsync(
            c => _maxio.ProductPricePoints.CreateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId.Value,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = currency, Price = (int)request.Price, Role = CurrencyPriceRole.Baseline } }
                }
            }, cancellationToken: c),
            (CreateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out var m) && m.Errors != null
                ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {string.Join(", ", ErrorTexts(kv.Value).Distinct())}")) : null,
            async c =>
            {
                var points = await _maxio.ProductPricePoints.ListProductPricePoints(new MaxioAdvancedBilling.Requests.ProductPricePoints.ListProductPricePointsRequest
                {
                    ProductId = planId,
                    CurrencyPrices = true,
                }, cancellationToken: c);
                var cp = points.PricePoints.FirstOrDefault(p => p.Id == pricePointId)?.CurrencyPrices?.FirstOrDefault(x => x.Currency == currency);
                return cp == null ? null : new CurrencyPricesResponse { CurrencyPrices = new[] { cp } };
            },
            "add currency price", ct);

        var cur = created.CurrencyPrices?.FirstOrDefault(c => c.Currency == currency) ?? created.CurrencyPrices?.FirstOrDefault();
        return new CurrencyPriceResponse(request.CorrelationId())
        {
            PlanId = planId,
            Currency = cur?.Currency ?? currency,
            Price = cur?.Price,
            FormattedPrice = cur?.FormattedPrice,
        };
    }

    // -------------------------------------------------------- subscriptions

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal principal, string? planHandle, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var user = await ResolveUserAsync(principal);
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();

        await RequireOfferedAsync(planHandle, ct);

        await using var lease = await ClaimAsync($"subscribe:{user.Id}:{planHandle}", "A subscription request for this plan is already in progress.", ct);

        var existingCustomer = true;
        try
        {
            await RunAsync<CustomerResponse, RawError>(
                c => _maxio.Customers.ReadCustomerByReference(new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = user.Id }, cancellationToken: c),
                e => RawText(e), null, "read customer", ct, null);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            existingCustomer = false;
        }

        var reference = Guid.NewGuid().ToString("N");
        var sub = new CreateSubscription
        {
            ProductHandle = planHandle,
            PaymentCollectionMethod = CollectionMethod.Remittance,
            Reference = reference,
        };
        if (existingCustomer)
        {
            sub = sub with { CustomerReference = user.Id };
        }
        else
        {
            var email = user.Email ?? user.UserName ?? "";
            var local = email.Contains('@') ? email.Substring(0, email.IndexOf('@')) : email;
            sub = sub with
            {
                CustomerAttributes = new CustomerAttributes
                {
                    Reference = user.Id,
                    Email = email,
                    FirstName = local.Length > 0 ? local : "Shopper",
                    LastName = "Customer",
                }
            };
        }

        var created = await WriteAsync(
            c => _maxio.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = sub }
            }, cancellationToken: c),
            (CreateSubscriptionError e) => ErrList(e.TryGetErrorListResponse1(out var l) ? l : null),
            // unknown outcome: look the subscription up by the reference we sent
            async c =>
            {
                try { return await _maxio.Subscriptions.FindSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: c); }
                catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
            },
            "create subscription", ct);
        if (created.Subscription == null) throw new BillingException(502, "Maxio returned no subscription.");
        return await ToDtoAsync(created.Subscription, ct);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(ClaimsPrincipal principal, int id, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var user = await ResolveUserAsync(principal);
        var sub = await GetOwnedAsync(id, user.Id, cts.Token);
        return await ToDtoAsync(sub, cts.Token);
    }

    public async Task<SubscriptionDto> PauseAsync(ClaimsPrincipal principal, int id, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var user = await ResolveUserAsync(principal);
        await GetOwnedAsync(id, user.Id, ct);
        var result = await SubWriteAsync(id,
            c => _maxio.SubscriptionStatus.PauseSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            (PauseSubscriptionError e) => ErrList(e.TryGetErrorListResponse1(out var l) ? l : null),
            s => s.State == SubscriptionState.OnHold, "pause subscription", ct);
        return await ToDtoAsync(result, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal principal, int id, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var user = await ResolveUserAsync(principal);
        await GetOwnedAsync(id, user.Id, ct);
        var result = await SubWriteAsync(id,
            c => _maxio.SubscriptionStatus.ResumeSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            (ResumeSubscriptionError e) => ErrList(e.TryGetErrorListResponse1(out var l) ? l : null),
            s => s.State != SubscriptionState.OnHold, "resume subscription", ct);
        return await ToDtoAsync(result, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(ClaimsPrincipal principal, int id, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var user = await ResolveUserAsync(principal);
        var current = await GetOwnedAsync(id, user.Id, ct);
        if (current.State == SubscriptionState.Canceled) throw new BillingException(409, "The subscription is already cancelled.");
        var result = await SubWriteAsync(id,
            c => _maxio.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions() }
            }, NoRetry, c),
            (CancelSubscriptionError e) => e.TryGetCancelSubscriptionErrorResponse(out var m) ? m.ToString() : null,
            s => s.State == SubscriptionState.Canceled, "cancel subscription", ct);
        return await ToDtoAsync(result, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(ClaimsPrincipal principal, int id, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var user = await ResolveUserAsync(principal);
        var current = await GetOwnedAsync(id, user.Id, ct);
        if (!IsRestartable(current.State)) throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        var result = await ReactivateAsync(id, ct);
        return await ToDtoAsync(result, ct);
    }

    public async Task<SubscriptionDto> SwitchPlanAsync(ClaimsPrincipal principal, int id, string? planHandle, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var user = await ResolveUserAsync(principal);
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();
        var current = await GetOwnedAsync(id, user.Id, ct);
        await RequireOfferedAsync(planHandle, ct);
        if (string.Equals(current.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase)
            && !IsRestartable(current.State))
        {
            throw new BillingException(409, "The subscription is already on this plan.");
        }

        Subscription result;
        if (current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing)
        {
            result = await SubWriteAsync(id,
                c => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle, PreservePeriod = true }
                    }
                }, cancellationToken: c),
                (MigrateSubscriptionProductError e) => ErrList(e.TryGetErrorListResponse1(out var l) ? l : null),
                s => string.Equals(s.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase), "switch plan", ct);
        }
        else if (IsRestartable(current.State))
        {
            // A cancelled subscription: change the product, then reactivate so the shopper ends up active on the new plan.
            var changed = string.Equals(current.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase)
                ? current
                : await SubWriteAsync(id,
                    c => _maxio.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = planHandle } }
                    }, NoRetry, c),
                    (UpdateSubscriptionError e) => ErrList(e.TryGetErrorListResponse1(out var l) ? l : null),
                    s => string.Equals(s.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase), "switch plan", ct);
            result = IsRestartable(changed.State) ? await ReactivateAsync(id, ct) : changed;
        }
        else
        {
            throw new BillingException(409, $"A subscription in state '{current.State}' cannot be switched right now.");
        }
        return await ToDtoAsync(result, ct);
    }

    public async Task<UsageDayResponse> GetUsageAsync(ClaimsPrincipal principal, int id, string? date, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var user = await ResolveUserAsync(principal);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        }
        var sub = await GetOwnedAsync(id, user.Id, ct);

        // The site's UTC offset is the offset Maxio puts on the subscription's timestamps.
        var offset = (sub.CreatedAt ?? sub.UpdatedAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var end = start.AddDays(1);

        var components = await ReadAsync(
            c => _maxio.SubscriptionComponents.ListSubscriptionComponents(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c),
            (RawError e) => RawText(e), "list components", ct, notFound: "Subscription not found.");

        var response = new UsageDayResponse(Guid.NewGuid()) { Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        foreach (var comp in components.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var dto = new ComponentUsageDto { ComponentId = comp!.ComponentId!.Value, ComponentName = comp.Name, ComponentHandle = comp.ComponentHandle };
            decimal total = 0;
            var pages = 0;
            while (true)
            {
                var pageNo = pages + 1;
                var page = await ReadAsync(
                    c => _maxio.SubscriptionComponents.ListUsages(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = comp.ComponentId.Value,
                        SinceDate = start,
                        UntilDate = end,
                        Page = pageNo,
                        PerPage = PerPage,
                    }, cancellationToken: c),
                    (RawError e) => RawText(e), "list usages", ct);
                pages++;
                foreach (var u in page.Select(p => p.Usage))
                {
                    if (u.CreatedAt == null || u.CreatedAt < start || u.CreatedAt >= end) continue;
                    var q = QuantityText(u.Quantity);
                    if (decimal.TryParse(q, NumberStyles.Number, CultureInfo.InvariantCulture, out var n)) total += n;
                    dto.Usages.Add(new UsageEntryDto { Id = u.Id, RecordedAt = u.CreatedAt, Quantity = q, Memo = u.Memo });
                }
                if (page.Count == 0) break;
                if (pages >= MaxPages) { response.Truncated = true; break; }
            }
            dto.TotalQuantity = total;
            response.Components.Add(dto);
        }
        return response;
    }

    public async Task<NextBillingDateResponse> SetNextBillingDateAsync(int id, string? date, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        }
        var sub = await ReadSubscriptionAsync(id, ct);
        var offset = (sub.CreatedAt ?? sub.UpdatedAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (at <= DateTimeOffset.UtcNow) throw new BillingException(400, "The next billing date must be in the future.");

        // Setting the same value twice converges, so the SDK may resend this PUT.
        var updated = await SubWriteAsync(id,
            c => _maxio.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: c),
            (UpdateSubscriptionError e) => ErrList(e.TryGetErrorListResponse1(out var l) ? l : null),
            s => s.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(s.CurrentPeriodEndsAt.Value.DateTime) == day,
            "set next billing date", ct);
        return new NextBillingDateResponse(Guid.NewGuid())
        {
            SubscriptionId = id,
            RequestedDate = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            CurrentPeriodEndsAt = updated.CurrentPeriodEndsAt,
        };
    }

    // -------------------------------------------------------------- helpers

    private static bool IsRestartable(SubscriptionState? s) =>
        s != null && (s == SubscriptionState.Canceled || s == SubscriptionState.Unpaid || s == SubscriptionState.TrialEnded);

    private Task<Subscription> ReactivateAsync(int id, CancellationToken ct) =>
        SubWriteAsync(id,
            c => _maxio.SubscriptionStatus.ReactivateSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                // keep what the shopper owes: the default would silently clear the balance
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, NoRetry, c),
            (ReactivateSubscriptionError e) => ErrList(e.TryGetErrorListResponse1(out var l) ? l : null),
            s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing, "restart subscription", ct);

    private static CancellationTokenSource Budget(CancellationToken requestCt)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestCt);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await _users.FindByNameAsync(name);
        return user ?? throw new BillingException(401, "The signed-in user is not known.");
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await ReadAsync(
            c => _maxio.Subscriptions.ReadSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            (RawError e) => RawText(e), "read subscription", ct, notFound: "Subscription not found.");
        return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    // A subscription that is not the caller's answers exactly like one that does not exist.
    private async Task<Subscription> GetOwnedAsync(int id, string userId, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct);
        if (sub.Customer?.Reference != userId) throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<(List<PlanDto> Plans, bool Truncated)> ReadOfferedAsync(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).Select(b => b.Brand).ToList();
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var pageNo = page;
            var batch = await ReadAsync(
                c => _maxio.Products.ListProducts(new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = pageNo, PerPage = PerPage }, cancellationToken: c),
                (RawError e) => RawText(e), "list plans", ct);
            if (batch.Count == 0) break;
            foreach (var p in batch.Select(b => b.Product).Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle)))
            {
                var family = p.ProductFamily?.Name;
                var brand = brands.FirstOrDefault(b => string.Equals(b, family, StringComparison.OrdinalIgnoreCase));
                plans.Add(ToPlan(p, brand));
            }
            if (page >= MaxPages) { truncated = true; break; }
        }
        return (plans, truncated);
    }

    // The offered set is the one source of truth for "a plan the shopper may be on".
    private async Task RequireOfferedAsync(string handle, CancellationToken ct)
    {
        var (plans, truncated) = await ReadOfferedAsync(ct);
        if (plans.Any(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase))) return;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to verify the plan right now.");
        throw new BillingException(400, $"'{handle}' is not a plan that can be subscribed to.");
    }

    private async Task<int> EnsureFamilyAsync(string brand, CancellationToken ct)
    {
        async Task<int?> Find(CancellationToken c)
        {
            var families = await _maxio.ProductFamilies.ListProductFamilies(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: c);
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var existing = await ReadAsync(Find, (RawError e) => RawText(e), "list product families", ct);
        if (existing != null) return existing.Value;

        await using var lease = await ClaimAsync($"family:{brand.ToLowerInvariant()}", "The brand's product family is already being created.", ct);
        var created = await WriteAsync(
            c => _maxio.ProductFamilies.CreateProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } }
            }, cancellationToken: c),
            (CreateProductFamilyError e) => ErrList(e.TryGetErrorListResponse1(out var l) ? l : null),
            async c =>
            {
                var id = await Find(c);
                return id == null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id, Name = brand } };
            },
            "create product family", ct);
        return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned no product family.");
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        State = s.State?.ToString(),
        Paid = await IsPaidAsync(s, ct),
        BalanceInCents = s.BalanceInCents,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    /// <summary>
    /// Paid means the shopper owes nothing: the balance is not positive, no open invoice has an amount due, and the
    /// subscription is not in a state Maxio uses for unpaid ones. Never guessed: unknown data answers 502.
    /// </summary>
    private async Task<bool> IsPaidAsync(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents == null) throw new BillingException(502, "Maxio did not report a balance for this subscription.");
        if (s.BalanceInCents > 0) return false;
        if (s.State == SubscriptionState.PastDue || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.SoftFailure) return false;
        if (s.Id == null) return true;

        var invoices = await ReadAsync(
            c => _maxio.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
            {
                SubscriptionId = s.Id,
                Status = InvoiceStatus.Open,
                PerPage = PerPage,
            }, cancellationToken: c),
            (RawError e) => RawText(e), "list invoices", ct);
        var list = invoices.Invoices ?? new List<Invoice>();
        foreach (var inv in list)
        {
            if (!decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due))
            {
                throw new BillingException(502, "Maxio returned an invoice with no readable amount due.");
            }
            if (due > 0) return false;
        }
        if (list.Count >= PerPage) throw new BillingException(502, "Cannot determine whether the subscription is paid.");
        return true;
    }

    private static PlanDto ToPlan(Product p, string? brand) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle,
        Name = p.Name,
        PriceInCents = p.PriceInCents,
        MonthlyPrice = p.PriceInCents == null ? null : p.PriceInCents / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.ToString(),
        Brand = brand,
    };

    private static string QuantityText(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return "";
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return q.TryGetString(out var s) ? s : "";
    }

    private static string Slug(string name) => Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private static IEnumerable<string> ErrorTexts(System.Text.Json.JsonElement v) =>
        v.ValueKind == System.Text.Json.JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.ToString())
            : new[] { v.ToString() };

    private static string? ErrList(ErrorListResponse1? l) => l == null ? null : string.Join("; ", l.Errors);

    private static string RawText(RawError e)
    {
        var text = e.ReadAsString();
        return text.Length > 300 ? text.Substring(0, 300) : text;
    }

    // ------------------------------------------------- claims (duplicates)

    private sealed class ClaimLease : IAsyncDisposable
    {
        private readonly CatalogContext _db;
        private readonly string _key;
        public ClaimLease(CatalogContext db, string key) { _db = db; _key = key; }

        public async ValueTask DisposeAsync()
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioWriteClaims.FindAsync(_key);
            if (claim != null)
            {
                _db.MaxioWriteClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
        }
    }

    // claim -> SDK call -> release. The primary key on the claim refuses a second concurrent claim.
    private async Task<ClaimLease> ClaimAsync(string key, string conflictMessage, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _db.MaxioWriteClaims.Add(new MaxioWriteClaim { Key = key, ClaimedAtUtc = DateTime.UtcNow });
                await _db.SaveChangesAsync(ct);
                return new ClaimLease(_db, key);
            }
            catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException || ex is ArgumentException)
            {
                _db.ChangeTracker.Clear();
                var held = await _db.MaxioWriteClaims.FindAsync(new object[] { key }, ct);
                if (attempt > 0 || held == null || DateTime.UtcNow - held.ClaimedAtUtc < ClaimTtl)
                {
                    throw new BillingException(409, conflictMessage);
                }
                // stale claim left by a dead process: clear it and try once more
                _db.MaxioWriteClaims.Remove(held);
                await _db.SaveChangesAsync(ct);
            }
        }
    }

    // ----------------------------------------------------- Maxio call guards

    private Task<T> ReadAsync<T, TErr>(Func<CancellationToken, Task<T>> call, Func<TErr, string?> describe, string what, CancellationToken ct, string? notFound = null)
        where TErr : class
        => RunAsync<T, TErr>(call, describe, null, what, ct, notFound);

    private async Task<Subscription> SubWriteAsync<TErr>(int id, Func<CancellationToken, Task<MaxioAdvancedBilling.Models.SubscriptionResponse>> call, Func<TErr, string?> describe,
        Func<Subscription, bool> done, string what, CancellationToken ct) where TErr : class
    {
        var r = await WriteAsync(call, describe,
            async c =>
            {
                var s = await ReadSubscriptionAsync(id, c);
                return done(s) ? new MaxioAdvancedBilling.Models.SubscriptionResponse { Subscription = s } : null;
            }, what, ct, notFound: "Subscription not found.");
        return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    /// <summary>
    /// A write. When the connection fails after Maxio may have acted, the outcome is settled by re-reading
    /// Maxio (<paramref name="settle"/>); if that cannot tell, the caller is told the outcome is unknown.
    /// </summary>
    private Task<T> WriteAsync<T, TErr>(Func<CancellationToken, Task<T>> call, Func<TErr, string?> describe, Func<CancellationToken, Task<T?>> settle, string what, CancellationToken ct, string? notFound = null)
        where TErr : class where T : class
        => RunAsync<T, TErr>(call, describe, settle, what, ct, notFound);

    private async Task<T> RunAsync<T, TErr>(Func<CancellationToken, Task<T>> call, Func<TErr, string?> describe, Func<CancellationToken, Task<T?>>? settle, string what, CancellationToken ct, string? notFound)
        where TErr : class
    {
        try
        {
            return await call(ct);
        }
        catch (ApiException<TErr> ex)
        {
            string? reason = null;
            try { reason = describe(ex.Error); } catch (Exception) { /* fall through to the generic reason */ }
            throw FromStatus(ex.StatusCode, reason, what, notFound, ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300 && settle != null)
        {
            return await SettleAsync(settle, what, ex, ct);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode >= 400 && (int)ex.StatusCode < 500) throw FromStatus(ex.StatusCode, null, what, notFound, ex);
            _logger.LogWarning(ex, "Maxio {What}: unreadable response (HTTP {Status})", what, (int)ex.StatusCode);
            throw new BillingException(502, $"Billing could not {what}: unreadable answer from the billing system.", ex);
        }
        catch (SdkConnectionException ex) when (settle != null)
        {
            return await SettleAsync(settle, what, ex, ct);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, what);
        }
    }

    private async Task<T> SettleAsync<T>(Func<CancellationToken, Task<T?>> settle, string what, Exception cause, CancellationToken ct)
    {
        _logger.LogWarning(cause, "Maxio {What}: outcome unknown, re-reading", what);
        try
        {
            var found = await settle(ct);
            if (found != null) return found;
        }
        catch (Exception reread)
        {
            _logger.LogWarning(reread, "Maxio {What}: re-read failed", what);
        }
        throw new BillingException(503, $"Billing could not confirm whether the request to {what} went through. Check before retrying.", cause);
    }

    private BillingException Translate(Exception ex, string what)
    {
        switch (ex)
        {
            case BillingException b: return b;
            case ApiException api: return FromStatus(api.StatusCode, null, what, null, ex);
            case SdkTimeoutException: return new BillingException(503, $"Billing did not answer in time ({what}).", ex);
            case SdkConnectionException: return new BillingException(503, $"Billing is unreachable ({what}).", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or were rejected");
                return new BillingException(502, "The billing system is unavailable.", ex);
            default: return new BillingException(502, $"Billing failed to {what}.", ex);
        }
    }

    private BillingException FromStatus(HttpStatusCode status, string? reason, string what, string? notFound, Exception ex)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio {What} answered HTTP {Status}: {Reason}", what, code, reason);
        if (code == 404) return new BillingException(404, notFound ?? reason ?? "Not found.", ex);
        if (code == 401 || code == 403) return new BillingException(502, "The billing system is unavailable.", ex);
        if (code == 429) return new BillingException(503, "The billing system is busy, try again shortly.", ex);
        if (code >= 400 && code < 500) return new BillingException(code, string.IsNullOrWhiteSpace(reason) ? $"Billing refused to {what}." : reason, ex);
        return new BillingException(502, $"Billing failed to {what}.", ex);
    }
}
