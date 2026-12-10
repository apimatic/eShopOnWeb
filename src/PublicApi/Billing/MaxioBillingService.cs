using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An app-side refusal or a translated Maxio failure, carrying the HTTP status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

public record PlanDto(int PlanId, string Handle, string Name, string? Description, long PriceInCents, decimal Price,
    int? Interval, string? IntervalUnit, int BrandId, string BrandName);

public record SubscriptionDto(int SubscriptionId, string? State, string? PlanHandle, string? PlanName, int? PlanId,
    long? BalanceInCents, bool Paid, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, string? Memo, string Quantity, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int ComponentId, string? Name, string? Handle, string? UnitName, decimal TotalQuantity,
    IReadOnlyList<UsageEntryDto> Usages, bool Truncated);

/// <summary>
/// Everything the endpoints need from Maxio. Maxio is the system of record: a shopper is linked to a Maxio
/// customer by customer reference (derived from the JWT user name) and a subscription belongs to a shopper
/// when its Maxio customer carries that reference.
/// </summary>
public class MaxioBillingService
{
    private const string CUSTOMER_REFERENCE_PREFIX = "eshop:";
    private const string FAMILY_HANDLE_PREFIX = "eshop-brand-";
    private const int PRODUCT_PAGE_SIZE = 100;
    private const int PRODUCT_MAX_PAGES = 50;
    private const int USAGE_PAGE_SIZE = 200;
    private const int USAGE_MAX_PAGES = 50;

    // Serializes read-then-create sequences within the process (customer / subscription / plan creation).
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var families = await Run<IReadOnlyList<ProductFamilyResponse>, RawError>("list product families",
            () => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));

        var brandByFamily = new Dictionary<int, CatalogBrand>();
        foreach (var f in families.Select(x => x.ProductFamily).Where(f => f?.Id != null))
        {
            var brand = MatchBrand(brands, f!);
            if (brand != null) brandByFamily[f!.Id!.Value] = brand;
        }

        var plans = new List<PlanDto>();
        var truncated = true;
        for (var page = 1; page <= PRODUCT_MAX_PAGES; page++)
        {
            var batch = await Run<IReadOnlyList<ProductResponse>, RawError>("list products",
                () => _client.Products.ListProducts(
                    new ListProductsRequest { Page = page, PerPage = PRODUCT_PAGE_SIZE }, cancellationToken: ct));
            foreach (var p in batch.Select(x => x.Product).Where(p => p != null))
            {
                var plan = ToPlan(p!, brandByFamily);
                if (plan != null) plans.Add(plan);
            }

            if (batch.Count < PRODUCT_PAGE_SIZE)
            {
                truncated = false;
                break;
            }
        }

        return (plans, truncated);
    }

    private static CatalogBrand? MatchBrand(IEnumerable<CatalogBrand> brands, ProductFamily family)
    {
        return brands.FirstOrDefault(b =>
            string.Equals(family.Handle, FAMILY_HANDLE_PREFIX + b.Id, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(family.Name, b.Brand, StringComparison.OrdinalIgnoreCase));
    }

    private static PlanDto? ToPlan(Product p, Dictionary<int, CatalogBrand> brandByFamily)
    {
        // Offered: not archived, belongs to a catalog brand, and subscribable without card details.
        if (p.Id == null || p.Handle == null || p.ArchivedAt != null || p.RequireCreditCard == true) return null;
        if (p.ProductFamily?.Id == null || !brandByFamily.TryGetValue(p.ProductFamily.Id.Value, out var brand)) return null;
        var cents = p.PriceInCents ?? 0;
        return new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, p.Description, cents, cents / 100m,
            p.Interval, p.IntervalUnit?.ToString(), brand.Id, brand.Brand);
    }

    private async Task<PlanDto> RequireOfferedPlanByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, _) = await ListPlansAsync(ct);
        return plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase))
               ?? throw new BillingException(404, $"Plan '{handle}' is not one of the plans on offer.");
    }

    // ----------------------------------------------------------- subscriptions

    public async Task<SubscriptionDto> SubscribeAsync(string username, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanByHandleAsync(planHandle, ct);

        using var _ = await LockAsync("user:" + username, ct);
        var customerId = await EnsureCustomerAsync(username, ct);

        var existing = await Run<IReadOnlyList<SubscriptionResponse>, RawError>("list customer subscriptions",
            () => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        if (existing.Any(s => s.Subscription?.Product?.Id == plan.PlanId && !IsEnded(s.Subscription.State)))
        {
            throw new BillingException(409,
                $"You already have a subscription to plan '{plan.Handle}'. Restart or switch it instead.");
        }

        var site = await ReadSiteAsync(ct);
        var created = await Run<SubscriptionResponse, CreateSubscriptionError>("create subscription",
            () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        // No card details: the shopper is invoiced / pays by remittance.
                        PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true
                            ? CollectionMethod.Remittance
                            : CollectionMethod.Invoice,
                    },
                },
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);

        var id = created.Subscription?.Id ?? throw new BillingException(502, "Maxio did not return the new subscription.");
        return await GetSubscriptionAsync(username, id, ct);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string username, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(username, id, ct);
        return ToDto(sub);
    }

    public async Task<SubscriptionDto> PauseAsync(string username, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(username, id, ct);
        if (sub.State == SubscriptionState.OnHold) throw new BillingException(409, "The subscription is already paused.");
        if (IsEnded(sub.State)) throw new BillingException(409, $"A {sub.State} subscription cannot be paused.");

        var res = await Run<SubscriptionResponse, PauseSubscriptionError>("pause subscription",
            () => _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);
        return ToDto(res.Subscription!);
    }

    public async Task<SubscriptionDto> ResumeAsync(string username, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(username, id, ct);
        if (sub.State != SubscriptionState.OnHold) throw new BillingException(409, "Only a paused subscription can be resumed.");

        var res = await Run<SubscriptionResponse, ResumeSubscriptionError>("resume subscription",
            () => _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);
        return ToDto(res.Subscription!);
    }

    public async Task<SubscriptionDto> CancelAsync(string username, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(username, id, ct);
        if (sub.State == SubscriptionState.Canceled) throw new BillingException(409, "The subscription is already cancelled.");

        var res = await Run<SubscriptionResponse, CancelSubscriptionError>("cancel subscription",
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct),
            e => e.TryGetCancelSubscriptionErrorResponse(out var c) ? Dump(c) : null);
        return ToDto(res.Subscription!);
    }

    public async Task<SubscriptionDto> RestartAsync(string username, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(username, id, ct);
        if (sub.State != SubscriptionState.Canceled) throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        return await ReactivateAsync(id, ct);
    }

    private async Task<SubscriptionDto> ReactivateAsync(int id, CancellationToken ct)
    {
        var res = await Run<SubscriptionResponse, ReactivateSubscriptionError>("restart subscription",
            () => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);
        return ToDto(res.Subscription!);
    }

    public async Task<SubscriptionDto> SwitchAsync(string username, int id, string? planHandle, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(username, id, ct);
        var plan = await RequireOfferedPlanByHandleAsync(planHandle, ct);
        if (sub.Product?.Id == plan.PlanId && sub.State != SubscriptionState.Canceled)
        {
            throw new BillingException(409, $"The subscription is already on plan '{plan.Handle}'.");
        }

        // A cancelled subscription is put back in service on the new plan: change the plan first
        // (so the old plan is never billed again), then restart it.
        if (sub.State == SubscriptionState.Canceled)
        {
            if (sub.Product?.Id != plan.PlanId)
            {
                // Maxio refuses a product migration on a cancelled subscription; a plain update accepts it.
                await Run<SubscriptionResponse, UpdateSubscriptionError>("switch plan",
                    () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);
            }

            return await ReactivateAsync(id, ct);
        }

        return await MigrateAsync(id, plan.Handle, ct);
    }

    private async Task<SubscriptionDto> MigrateAsync(int id, string handle, CancellationToken ct)
    {
        var res = await Run<SubscriptionResponse, MigrateSubscriptionProductError>("switch plan",
            () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = handle },
                },
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);
        var dto = ToDto(res.Subscription!);
        if (!string.Equals(dto.PlanHandle, handle, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(502, "Maxio did not put the subscription on the requested plan.");
        }

        return dto;
    }

    public async Task<(DateTimeOffset Date, IReadOnlyList<ComponentUsageDto> Components)> GetUsageAsync(
        string username, int id, DateOnly date, CancellationToken ct)
    {
        await LoadOwnedAsync(username, id, ct);
        var comps = await Run<IReadOnlyList<SubscriptionComponentResponse>, RawError>("list subscription components",
            () => _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        var result = new List<ComponentUsageDto>();
        foreach (var c in comps.Select(x => x.Component).Where(c => c?.ComponentId != null))
        {
            var kind = c!.Kind;
            if (kind != ComponentKind.MeteredComponent && kind != ComponentKind.PrepaidUsageComponent) continue;

            var usages = new List<UsageEntryDto>();
            var truncated = true;
            for (var page = 1; page <= USAGE_MAX_PAGES; page++)
            {
                var componentId = c.ComponentId!.Value;
                var p = page;
                // Query a window one day wider on each side, then keep the usages recorded on the chosen day.
                var from = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(-1);
                var until = from.AddDays(3);
                var batch = await Run<IReadOnlyList<UsageResponse>, RawError>("list usages",
                    () => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = from,
                        UntilDate = until,
                        Page = p,
                        PerPage = USAGE_PAGE_SIZE,
                    }, cancellationToken: ct));
                foreach (var u in batch.Select(x => x.Usage).Where(u => u != null))
                {
                    if (u!.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != date) continue;
                    usages.Add(new UsageEntryDto(u.Id, u.Memo, QuantityText(u.Quantity), u.CreatedAt));
                }

                if (batch.Count < USAGE_PAGE_SIZE)
                {
                    truncated = false;
                    break;
                }
            }

            decimal total = 0;
            foreach (var u in usages)
            {
                if (decimal.TryParse(u.Quantity, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var q)) total += q;
            }

            result.Add(new ComponentUsageDto(c.ComponentId!.Value, c.Name, c.ComponentHandle, c.UnitName, total, usages,
                truncated));
        }

        return (new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), result);
    }

    // ------------------------------------------------------------------- staff

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, int brandId, string? description,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        var cents = ToCents(monthlyPrice);
        if (cents < 0) throw new BillingException(400, "monthlyPrice must not be negative.");

        var brand = (await _brands.ListAsync(ct)).FirstOrDefault(b => b.Id == brandId)
                    ?? throw new BillingException(400, $"Brand {brandId} is not a brand in the catalog.");

        using var _ = await LockAsync($"plan:{brandId}:{name.Trim().ToLowerInvariant()}", ct);

        var families = await Run<IReadOnlyList<ProductFamilyResponse>, RawError>("list product families",
            () => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        var family = families.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f?.Id != null && f.ArchivedAt == null && MatchBrand(new[] { brand }, f) != null);
        if (family == null)
        {
            var createdFamily = await Run<ProductFamilyResponse, CreateProductFamilyError>("create product family",
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily
                        {
                            Name = brand.Brand,
                            Handle = FAMILY_HANDLE_PREFIX + brand.Id,
                        },
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);
            family = createdFamily.ProductFamily;
        }

        var familyId = family?.Id ?? throw new BillingException(502, "Maxio did not return the product family.");

        var (existing, _) = await ListPlansAsync(ct);
        if (existing.Any(p => p.BrandId == brandId && string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            throw new BillingException(409, $"A plan named '{name.Trim()}' already exists for this brand.");
        }

        var created = await Run<ProductResponse, CreateProductError>("create product",
            () => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Description = string.IsNullOrWhiteSpace(description) ? name.Trim() : description,
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false,
                        Handle = PlanHandle(brand.Id, name),
                    },
                },
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);

        var p = created.Product ?? throw new BillingException(502, "Maxio did not return the new plan.");
        return new PlanDto(p.Id!.Value, p.Handle ?? PlanHandle(brand.Id, name), p.Name ?? name.Trim(), p.Description, cents, cents / 100m,
            p.Interval, p.IntervalUnit?.ToString(), brand.Id, brand.Brand);
    }

    public async Task<(string Currency, decimal Price)> SetCurrencyPriceAsync(int planId, string? currency, decimal price,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        currency = currency.Trim().ToUpperInvariant();
        if (price < 0) throw new BillingException(400, "price must not be negative.");

        var (plans, _) = await ListPlansAsync(ct);
        if (plans.All(p => p.PlanId != planId)) throw new BillingException(404, $"Plan {planId} is not one of the plans on offer.");

        var site = await ReadSiteAsync(ct);
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(400, $"{currency} is the site's own currency; use the plan's monthly price.");
        }

        // When the site lists its extra currencies, only those may be priced; when it lists none, Maxio decides.
        if (site.NonPrimaryCurrencies is { Count: > 0 } &&
            !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
        {
            throw new BillingException(400,
                $"{currency} is not enabled on the billing site (enabled: {string.Join(", ", site.NonPrimaryCurrencies ?? Array.Empty<string>())}).");
        }

        using var _ = await LockAsync($"currency:{planId}:{currency}", ct);

        var product = await Run<ProductResponse, RawError>("read product",
            () => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct));
        var pricePointId = product.Product?.DefaultProductPricePointId
                           ?? throw new BillingException(502, "The plan has no default price point.");

        var point = await Run<ProductPricePointResponse, RawError>("read price point",
            () => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: ct));

        var existing = point.PricePoint.CurrencyPrices?
            .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

        CurrencyPricesResponse res;
        if (existing?.Id != null)
        {
            res = await Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>("update currency price",
                () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price } },
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorArrayMapResponse1(out var m) ? Dump(m.Errors) : null);
        }
        else
        {
            res = await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>("create currency price",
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
                                Price = checked((int)decimal.Truncate(price)),
                                Role = CurrencyPriceRole.Baseline,
                            },
                        },
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorArrayMapResponse1(out var m) ? Dump(m.Errors) : null);
        }

        // The create call takes whole units only: create at the whole part, then set the exact price with an update.
        if (existing?.Id == null && price != decimal.Truncate(price))
        {
            var createdId = res.CurrencyPrices?
                .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))?.Id;
            if (createdId != null)
            {
                res = await Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>("update currency price",
                    () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = createdId.Value, Price = (double)price } },
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorArrayMapResponse1(out var m) ? Dump(m.Errors) : null);
            }
        }

        var stored = res.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        return (currency, stored?.Price is double d ? (decimal)d : price);
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
        {
            throw new BillingException(409, $"The next billing date can only be set on an active or trialing subscription (it is {sub.State}).");
        }

        // Interpret the date in the billing site's own time zone, taken from the offset Maxio reports.
        var offset = (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
        if (at <= DateTimeOffset.UtcNow) throw new BillingException(400, "The next billing date must be in the future.");

        var res = await Run<SubscriptionResponse, UpdateSubscriptionError>("set next billing date",
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null);

        var recorded = res.Subscription!.NextAssessmentAt ?? res.Subscription.CurrentPeriodEndsAt;
        if (recorded != null && DateOnly.FromDateTime(recorded.Value.DateTime) != date)
        {
            throw new BillingException(422, $"Maxio recorded the next billing date as {recorded:yyyy-MM-dd}, not {date:yyyy-MM-dd}.");
        }

        return ToDto(res.Subscription!);
    }

    // ----------------------------------------------------------------- helpers

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var res = await Run<SubscriptionResponse, RawError>("read subscription",
            () => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct));
        return res.Subscription ?? throw new BillingException(404, $"Subscription {id} was not found.");
    }

    private async Task<Subscription> LoadOwnedAsync(string username, int id, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct);
        if (!string.Equals(sub.Customer?.Reference, CUSTOMER_REFERENCE_PREFIX + username, StringComparison.Ordinal))
        {
            // Never reveal other shoppers' subscriptions.
            throw new BillingException(404, $"Subscription {id} was not found.");
        }

        return sub;
    }

    private async Task<int> EnsureCustomerAsync(string username, CancellationToken ct)
    {
        var reference = CUSTOMER_REFERENCE_PREFIX + username;
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            if (found.Customer?.Id != null) return found.Customer.Id.Value;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // no customer yet: create one below
        }
        catch (Exception ex) when (ex is not BillingException and not OperationCanceledException)
        {
            throw Translate("find customer", ex, null);
        }

        var user = await _users.FindByNameAsync(username);
        var email = user?.Email ?? username;
        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        var created = await Run<CustomerResponse, CreateCustomerError>("create customer",
            () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = local,
                        LastName = "Shopper",
                        Email = email,
                        Reference = reference,
                    },
                },
            }, cancellationToken: ct),
            e => e.TryGetCustomerErrorResponse1(out var c) ? Dump(c) : null);
        return created.Customer?.Id ?? throw new BillingException(502, "Maxio did not return the new customer.");
    }

    private async Task<Site> ReadSiteAsync(CancellationToken ct)
    {
        var res = await Run<SiteResponse, RawError>("read site", () => _client.Sites.ReadSite(cancellationToken: ct));
        return res.Site ?? throw new BillingException(502, "Maxio did not return the billing site.");
    }

    private static bool IsEnded(SubscriptionState? s) =>
        s == SubscriptionState.Canceled || s == SubscriptionState.Expired || s == SubscriptionState.FailedToCreate;

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.Id == null) throw new BillingException(502, "Maxio returned a subscription without an id.");
        // Paid: nothing is owed. An unknown balance is never reported as paid.
        if (s.BalanceInCents == null) throw new BillingException(502, "Maxio did not report the subscription balance.");
        return new SubscriptionDto(s.Id.Value, s.State?.ToString(), s.Product?.Handle, s.Product?.Name, s.Product?.Id,
            s.BalanceInCents, s.BalanceInCents <= 0, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);
    }

    private static string QuantityText(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q) =>
        q == null
            ? "0"
            : q.Match(onString: x => x,
                onInt: i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                otherwise: j => j.ToString());

    private static string PlanHandle(int brandId, string name)
    {
        var slug = new string(name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        return $"eshop-{brandId}-{slug.Trim('-')}";
    }

    private static long ToCents(decimal price)
    {
        var cents = price * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, "monthlyPrice must have at most two decimals.");
        return (long)cents;
    }

    private static string? Dump(object? body) => body == null ? null : System.Text.Json.JsonSerializer.Serialize(body);

    private static string? Join(IReadOnlyList<string>? errors) => errors == null ? null : string.Join("; ", errors);

    private static async Task<IDisposable> LockAsync(string key, CancellationToken ct)
    {
        var sem = Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct);
        return new Releaser(sem);
    }

    private sealed class Releaser(SemaphoreSlim sem) : IDisposable
    {
        public void Dispose() => sem.Release();
    }

    /// <summary>Runs a Maxio call and translates every failure into a <see cref="BillingException"/>.</summary>
    private async Task<T> Run<T, TError>(string what, Func<Task<T>> call, Func<TError, string?>? describe = null)
        where TError : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            string? reason = null;
            if (ex.Error is RawError raw) reason = SafeRaw(raw);
            else if (describe != null) reason = describe(ex.Error);
            throw Translate(what, ex, reason);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (Exception ex) when (ex is SdkException or ApiException)
        {
            throw Translate(what, ex, null);
        }
    }

    private static string? SafeRaw(RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            return string.IsNullOrWhiteSpace(s) ? null : (s.Length > 500 ? s[..500] : s);
        }
        catch
        {
            return null;
        }
    }

    private BillingException Translate(string what, Exception ex, string? reason)
    {
        var correlation = System.Diagnostics.Activity.Current?.Id;
        _logger.LogWarning(ex, "Maxio call '{What}' failed ({Type}) trace {Trace}", what, ex.GetType().Name, correlation);

        if (ex is ApiException api)
        {
            var status = (int)api.StatusCode;
            var text = string.IsNullOrWhiteSpace(reason) ? $"Maxio refused to {what}." : $"Maxio refused to {what}: {reason}";
            // The caller's own mistakes keep their status; our credentials, quota and Maxio outages are not the caller's fault.
            if (status == 404) return new BillingException(404, text, ex);
            if (status is 401 or 403) return new BillingException(502, "The billing system rejected this application's credentials.", ex);
            if (status == 429) return new BillingException(503, "The billing system is busy, try again shortly.", ex);
            if (status is >= 400 and < 500) return new BillingException(status == 422 ? 422 : status, text, ex);
            return new BillingException(502, $"The billing system failed to {what}.", ex);
        }

        if (ex is SdkTimeoutException)
        {
            return new BillingException(504, $"The billing system did not answer in time to {what}; the outcome is unknown, check the subscription before retrying.", ex);
        }

        return new BillingException(502, $"The billing system is unavailable ({what}).", ex);
    }
}
