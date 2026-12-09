using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, long? PriceInCents, string? Brand);
public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool Paid, long BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);
public record UsageDto(int? ComponentId, string? ComponentHandle, string? Quantity, string? Memo, DateTimeOffset? CreatedAt);

/// <summary>
/// Billing use cases over Maxio. The app refuses only malformed input and subscriptions the caller does not own;
/// everything else (does the plan exist, may this state change happen) is judged by Maxio and relayed as a 4xx.
/// </summary>
public class BillingService
{
    private const int MaxPages = 50;
    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> users,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _users = users;
        _brands = brands;
        _logger = logger;
    }

    private Task<T> Run<T>(Func<CancellationToken, Task<T>> call, string op, CancellationToken ct, int seconds = 30)
    {
        return MaxioErrors.Run(async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(seconds));
            return await call(cts.Token);
        }, _logger, op);
    }

    private async Task<ApplicationUser> CurrentUser(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await _users.FindByNameAsync(name);
        return user ?? throw new BillingException(401, "The signed-in user could not be identified.");
    }

    // ---- shopper features ----

    public async Task<IReadOnlyList<PlanDto>> ListPlans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var batch = await Run(t => _client.Products.ListProducts(new Req.Products.ListProductsRequest { Page = p, PerPage = 200 }, cancellationToken: t), "ListProducts", ct);
            plans.AddRange(batch.Where(b => b.Product != null).Select(b => ToPlan(b.Product!)));
            if (batch.Count == 0) break;
        }
        return plans;
    }

    private static PlanDto ToPlan(Product p) => new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.PriceInCents, p.ProductFamily?.Name);

    public async Task<SubscriptionDto> Subscribe(ClaimsPrincipal principal, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var user = await CurrentUser(principal);
        var customerId = await EnsureCustomer(user, ct);

        var resp = await Run(t => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = planHandle.Trim(),
                    CustomerId = customerId,
                    PaymentCollectionMethod = CollectionMethod.Remittance,
                    Reference = Guid.NewGuid().ToString("N"),
                },
            },
        }, cancellationToken: t), "CreateSubscription", ct);
        return ToDto(resp.Subscription ?? throw new BillingException(502, "Maxio returned no subscription."));
    }

    private async Task<int> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        try
        {
            var found = await Run(t => _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = user.Id }, cancellationToken: t), "ReadCustomerByReference", ct);
            if (found.Customer?.Id is int existing) return existing;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { }

        var email = user.Email ?? user.UserName ?? user.Id;
        var local = (user.UserName ?? email).Split('@')[0];
        var created = await Run(t => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { FirstName = local, LastName = local, Email = email, Reference = user.Id },
            },
        }, cancellationToken: t), "CreateCustomer", ct);
        return created.Customer?.Id ?? throw new BillingException(502, "Maxio returned no customer.");
    }

    /// <summary>Reads a subscription and refuses (404) unless it belongs to the caller.</summary>
    private async Task<Subscription> Owned(ClaimsPrincipal principal, int subscriptionId, CancellationToken ct)
    {
        var user = await CurrentUser(principal);
        var resp = await Run(t => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), "ReadSubscription", ct);
        var sub = resp.Subscription;
        if (sub == null || sub.Customer?.Reference != user.Id)
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s) => new(s.Id ?? 0, s.State?.ToString(), s.Product?.Handle, s.Product?.Name,
        (s.BalanceInCents ?? 0) <= 0, s.BalanceInCents ?? 0, s.CurrentPeriodEndsAt, s.CanceledAt);

    public async Task<SubscriptionDto> Get(ClaimsPrincipal principal, int id, CancellationToken ct) =>
        ToDto(await Owned(principal, id, ct));

    public async Task<SubscriptionDto> Pause(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        await Owned(principal, id, ct);
        var r = await Run(t => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), "PauseSubscription", ct);
        return ToDto(r.Subscription!);
    }

    public async Task<SubscriptionDto> Resume(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        await Owned(principal, id, ct);
        var r = await Run(t => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), "ResumeSubscription", ct);
        return ToDto(r.Subscription!);
    }

    public async Task<SubscriptionDto> Cancel(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        await Owned(principal, id, ct);
        var r = await Run(t => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), "CancelSubscription", ct);
        return ToDto(r.Subscription!);
    }

    public async Task<SubscriptionDto> Restart(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        await Owned(principal, id, ct);
        var r = await Run(t => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: t), "ReactivateSubscription", ct);
        return ToDto(r.Subscription!);
    }

    public async Task<SubscriptionDto> Switch(ClaimsPrincipal principal, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        await Owned(principal, id, ct);
        var r = await Run(t => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = planHandle.Trim() } },
        }, cancellationToken: t), "UpdateSubscription(switch)", ct);
        return ToDto(r.Subscription!);
    }

    public async Task<(DateOnly Date, IReadOnlyList<UsageDto> Usages, bool Truncated)> Usage(ClaimsPrincipal principal, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", out var day))
            throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");
        await Owned(principal, id, ct);

        var comps = await Run(t => _client.SubscriptionComponents.ListSubscriptionComponents(new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), "ListSubscriptionComponents", ct);
        var metered = comps.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent).ToList();

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var usages = new List<UsageDto>();
        var truncated = false;
        foreach (var comp in metered)
        {
            var componentId = comp!.ComponentId!.Value;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var p = page;
                var batch = await Run(t => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = 200,
                }, cancellationToken: t), "ListUsages", ct, 60);
                usages.AddRange(batch.Where(b => b.Usage != null).Select(b => b.Usage!).Select(u => new UsageDto(
                    u.ComponentId ?? componentId, u.ComponentHandle ?? comp.ComponentHandle,
                    u.Quantity?.Match(s => s, i => i.ToString(), j => j.ToString()),
                    u.Memo, u.CreatedAt)));
                if (batch.Count < 200) break;
            }
        }
        return (day, usages, truncated);
    }

    // ---- staff features ----

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null or <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value)
            throw new BillingException(400, "monthlyPrice is required, must be positive and have at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(brand) && brandId == null)
            throw new BillingException(400, "brand is required.");

        var brands = await _brands.ListAsync(ct);
        var match = brandId != null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null)
            throw new BillingException(422, "brand must be one of the brands in the shop's catalog.");

        var familyId = await EnsureFamily(match.Brand, ct);
        var resp = await Run(t => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
        {
            ProductFamilyId = familyId.ToString(),
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name.Trim(),
                    Handle = Slug(name),
                    Description = $"{name.Trim()} ({match.Brand})",
                    PriceInCents = (long)(monthlyPrice.Value * 100m),
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    RequireCreditCard = false,
                },
            },
        }, cancellationToken: t), "CreateProduct", ct);
        return ToPlan(resp.Product ?? throw new BillingException(502, "Maxio returned no product."));
    }

    private async Task<int> EnsureFamily(string brand, CancellationToken ct)
    {
        var families = await Run(t => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t), "ListProductFamilies", ct);
        var existing = families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Id != null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase));
        if (existing?.Id != null) return existing.Id.Value;
        var created = await Run(t => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
        {
            Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand, Handle = "brand-" + Slug(brand) } },
        }, cancellationToken: t), "CreateProductFamily", ct);
        return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned no product family.");
    }

    public async Task<IReadOnlyList<CurrencyPrice>> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
            throw new BillingException(400, "currency is required and must be a 3-letter ISO code.");
        if (price is null or <= 0)
            throw new BillingException(400, "price is required and must be positive.");
        if (price.Value != decimal.Truncate(price.Value))
            throw new BillingException(400, "price must be a whole number of currency units.");

        var product = await Run(t => _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t), "ReadProduct", ct);
        var pricePointId = product.Product?.DefaultProductPricePointId ?? product.Product?.ProductPricePointId
            ?? throw new BillingException(502, "Maxio returned no price point for the plan.");

        var resp = await Run(t => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
        {
            ProductPricePointId = pricePointId,
            Body = new CreateProductCurrencyPricesRequest
            {
                CurrencyPrices = new List<CreateProductCurrencyPrice>
                {
                    new() { Currency = currency.Trim().ToUpperInvariant(), Price = (int)price.Value, Role = CurrencyPriceRole.Baseline },
                },
            },
        }, cancellationToken: t), "CreateProductCurrencyPrices", ct);
        return resp.CurrencyPrices ?? new List<CurrencyPrice>();
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", out var day))
            throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var r = await Run(t => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
        }, cancellationToken: t), "UpdateSubscription(next billing)", ct);
        return ToDto(r.Subscription!);
    }

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(c) && c < 128 ? c : '-');
        return string.Join("-", sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }
}
