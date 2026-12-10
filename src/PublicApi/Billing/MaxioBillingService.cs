using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.BillingEndpoints;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Everything the billing endpoints do. Maxio is the billing system of record; the only local state is
/// ownership (which user holds which subscription) and the claims that stop a write being made twice.
/// </summary>
public sealed class MaxioBillingService : IDisposable
{
    /// <summary>Bounds ONE attempt of one SDK call.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Bounds everything one HTTP request does against Maxio (all calls, all attempts).</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    private const int PerPage = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(2);

    // Writes are never resent by the SDK: an unknown outcome is settled by re-reading, not by resending.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;
    private CancellationTokenSource? _budget;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _users = users;
        _logger = logger;
    }

    public void Dispose() => _budget?.Dispose();

    // ------------------------------------------------------------------------------------------------
    // Plans
    // ------------------------------------------------------------------------------------------------

    public async Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct)
    {
        var brands = await _db.CatalogBrands.AsNoTracking().Select(b => b.Brand).ToListAsync(ct);
        var families = await Call(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);

        var plans = new List<PlanDto>();
        var truncated = false;
        foreach (var family in families.Select(f => f.ProductFamily).Where(f => f?.Id is not null && f.Name is not null))
        {
            var brand = brands.FirstOrDefault(b => string.Equals(b, family!.Name, StringComparison.OrdinalIgnoreCase));
            if (brand is null) continue; // not one of the shop's brands: not a plan this shop offers

            for (var page = 1; ; page++)
            {
                var products = await Call(t => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = family!.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: t), ct);

                foreach (var p in products.Select(r => r.Product))
                {
                    if (p?.Id is null || p.Handle is null || p.Name is null) continue;
                    if (p.ArchivedAt is not null) continue;      // retired plans cannot be subscribed to
                    if (p.RequireCreditCard == true) continue;   // would need card details, which shoppers do not give
                    plans.Add(ToDto(p, brand));
                }

                if (products.Count < PerPage) break;
                if (page >= MaxPages) { truncated = true; break; }
            }
        }

        return (plans, truncated);
    }

    private async Task<PlanDto> RequireOfferedPlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");

        var (plans, truncated) = await ListPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is not null) return plan;

        if (truncated)
            throw new BillingException(503, "The plan catalog is too large to check right now; try again later.");
        throw new BillingException(404, $"'{planHandle}' is not a plan that can be subscribed to.");
    }

    private static PlanDto ToDto(Product p, string brand) => new()
    {
        PlanId = p.Id!.Value,
        Handle = p.Handle!,
        Name = p.Name!,
        Description = p.Description,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
        Brand = brand,
    };

    // ------------------------------------------------------------------------------------------------
    // Shopper: subscriptions
    // ------------------------------------------------------------------------------------------------

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal principal, string? planHandle, CancellationToken ct)
    {
        var user = await ResolveUserAsync(principal);
        var plan = await RequireOfferedPlanAsync(planHandle, ct);

        // No card is collected: the shopper is invoiced (remittance), which the site must allow.
        var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var customerId = await EnsureCustomerAsync(user, ct);

        // claim -> SDK call -> record the result
        var link = await ClaimSubscriptionAsync(user.Id, plan.Handle, ct);
        Subscription created;
        try
        {
            created = (await Call(t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                        Reference = link.Reference,
                    },
                },
            }, NoRetry, t), ct)).Subscription
                ?? throw new BillingException(502, "Maxio did not return the new subscription.", outcomeUnknown: true);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            // The write may have landed: look it up by the reference we sent before reporting anything.
            var found = await TryFindByReferenceAsync(link.Reference, ct);
            if (found?.Id is null)
                throw new BillingException(503, "Maxio did not confirm the subscription; its outcome is unknown. Try again shortly.", outcomeUnknown: true, inner: ex);
            created = found;
        }
        catch (BillingException)
        {
            // Maxio refused the call: release the claim so the shopper can try again.
            _db.MaxioSubscriptionLinks.Remove(link);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        link.MaxioSubscriptionId = created.Id;
        await _db.SaveChangesAsync(CancellationToken.None);
        return ToDto(created, plan.Handle);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(ClaimsPrincipal principal, int subscriptionId, CancellationToken ct)
    {
        var user = await ResolveUserAsync(principal);
        var link = await RequireOwnedAsync(user.Id, subscriptionId, ct);
        var sub = await ReadOwnedSubscriptionAsync(user.Id, subscriptionId, ct);
        return ToDto(sub, link.PlanHandle);
    }

    public async Task<SubscriptionDto> PauseAsync(ClaimsPrincipal principal, int subscriptionId, CancellationToken ct)
    {
        var (link, sub, user) = await LoadAsync(principal, subscriptionId, ct);
        var state = sub.State;
        if (state == SubscriptionState.OnHold || state == SubscriptionState.Paused)
            throw new BillingException(409, "The subscription is already paused.");
        if (state != SubscriptionState.Active && state != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription that is {Describe(state)} cannot be paused.");

        var updated = await StateChangeAsync(subscriptionId, t => _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, t),
            s => s.State == SubscriptionState.OnHold, ct);
        return ToDto(updated, link.PlanHandle);
    }

    public async Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal principal, int subscriptionId, CancellationToken ct)
    {
        var (link, sub, _) = await LoadAsync(principal, subscriptionId, ct);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, "Only a paused subscription can be resumed.");

        var updated = await StateChangeAsync(subscriptionId, t => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, t),
            s => s.State != SubscriptionState.OnHold, ct);
        return ToDto(updated, link.PlanHandle);
    }

    public async Task<SubscriptionDto> CancelAsync(ClaimsPrincipal principal, int subscriptionId, CancellationToken ct)
    {
        var (link, sub, _) = await LoadAsync(principal, subscriptionId, ct);
        if (sub.State == SubscriptionState.Canceled)
            throw new BillingException(409, "The subscription is already canceled.");
        if (sub.State == SubscriptionState.Expired)
            throw new BillingException(409, "The subscription has expired and cannot be canceled.");

        var updated = await StateChangeAsync(subscriptionId, t => _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, t),
            s => s.State == SubscriptionState.Canceled, ct);
        return ToDto(updated, link.PlanHandle);
    }

    public async Task<SubscriptionDto> RestartAsync(ClaimsPrincipal principal, int subscriptionId, CancellationToken ct)
    {
        var (link, sub, _) = await LoadAsync(principal, subscriptionId, ct);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, "Only a canceled subscription can be restarted.");

        var updated = await ReactivateAsync(subscriptionId, ct);
        return ToDto(updated, link.PlanHandle);
    }

    public async Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal principal, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        var (link, sub, user) = await LoadAsync(principal, subscriptionId, ct);
        var plan = await RequireOfferedPlanAsync(planHandle, ct);

        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on that plan.");
        if (await _db.MaxioSubscriptionLinks.AnyAsync(l => l.UserId == user.Id && l.PlanHandle == plan.Handle && l.MaxioSubscriptionId != subscriptionId, ct))
            throw new BillingException(409, "You already have another subscription to that plan.");

        Subscription result;
        var state = sub.State;
        if (state == SubscriptionState.Canceled)
        {
            // A canceled subscription cannot be migrated: change its product, then bring it back so it is on the new plan.
            await ChangeProductAsync(subscriptionId, plan.Handle, ct);
            result = await ReactivateAsync(subscriptionId, ct);
        }
        else if (state == SubscriptionState.Active || state == SubscriptionState.Trialing)
        {
            result = await StateChangeAsync(subscriptionId, t => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                    },
                }, NoRetry, t),
                s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase), ct);
        }
        else if (state == SubscriptionState.OnHold)
        {
            throw new BillingException(409, "Resume the paused subscription before switching its plan.");
        }
        else
        {
            throw new BillingException(409, $"A subscription that is {Describe(state)} cannot be switched.");
        }

        // the plan handle is part of the key: move the ownership record to the new plan
        var moved = new MaxioSubscriptionLink
        {
            UserId = link.UserId,
            PlanHandle = plan.Handle,
            Reference = link.Reference,
            MaxioSubscriptionId = link.MaxioSubscriptionId,
            ClaimedAtUtc = link.ClaimedAtUtc,
        };
        _db.MaxioSubscriptionLinks.Remove(link);
        _db.MaxioSubscriptionLinks.Add(moved);
        await _db.SaveChangesAsync(CancellationToken.None);
        return ToDto(result, moved.PlanHandle);
    }

    public async Task<UsageDayDto> GetUsageAsync(ClaimsPrincipal principal, int subscriptionId, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a calendar date formatted YYYY-MM-DD.");

        var user = await ResolveUserAsync(principal);
        await RequireOwnedAsync(user.Id, subscriptionId, ct);
        await ReadOwnedSubscriptionAsync(user.Id, subscriptionId, ct);

        var components = await Call(t => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct);

        var result = new UsageDayDto { SubscriptionId = subscriptionId, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        // Maxio reads the bounds as midnight on the dates given: since = the day, until = the next day.
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);

        var metered = components.Select(c => c.Component)
            .Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent)
            .GroupBy(c => c!.ComponentId!.Value).Select(g => g.First()!);

        foreach (var component in metered)
        {
            var dto = new UsageComponentDto { ComponentId = component.ComponentId!.Value, ComponentHandle = component.ComponentHandle, Name = component.Name };
            for (var page = 1; ; page++)
            {
                var usages = await Call(t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = subscriptionId,
                    ComponentId = component.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: t), ct);

                foreach (var u in usages.Select(r => r.Usage))
                {
                    if (u is null) continue;
                    // the upper bound is inclusive: drop anything stamped on the following day
                    if (u.CreatedAt is { } created && DateOnly.FromDateTime(created.DateTime) != day) continue;
                    var qty = ReadQuantity(u.Quantity);
                    dto.Usages.Add(new UsageRecordDto { Id = u.Id, Quantity = qty, Memo = u.Memo, RecordedAt = u.CreatedAt });
                    dto.TotalQuantity += qty ?? 0;
                }

                if (usages.Count < PerPage) break;
                if (page >= MaxPages) { result.Truncated = true; break; }
            }
            result.Components.Add(dto);
        }

        return result;
    }

    private static decimal? ReadQuantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q is null) return null;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    // ------------------------------------------------------------------------------------------------
    // Staff
    // ------------------------------------------------------------------------------------------------

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice is required and must be a positive amount with at most two decimals.");

        var catalogBrands = await _db.CatalogBrands.AsNoTracking().Select(b => b.Brand).ToListAsync(ct);
        var catalogBrand = catalogBrands.FirstOrDefault(b => string.Equals(b, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand is null)
            throw new BillingException(422, $"'{brand}' is not one of the brands in the shop's catalog.");

        name = name.Trim();
        var handle = Slug(catalogBrand) + "-" + Slug(name);
        var cents = (long)(monthlyPrice.Value * 100m);

        // claim -> SDK calls -> record the result
        var claim = await ClaimPlanAsync(handle, ct);

        try
        {
            var familyId = await EnsureFamilyAsync(catalogBrand, ct);
            Product product;
            try
            {
                product = (await Call(t => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = handle,
                            Description = name,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, NoRetry, t), ct)).Product ?? throw new BillingException(502, "Maxio did not return the new plan.", outcomeUnknown: true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var found = await TryReadProductByHandleAsync(handle, ct);
                if (found is null)
                    throw new BillingException(503, "Maxio did not confirm the plan; its outcome is unknown. Try again shortly.", outcomeUnknown: true, inner: ex);
                product = found;
            }

            claim.MaxioProductId = product.Id;
            await _db.SaveChangesAsync(CancellationToken.None);
            return ToDto(product, catalogBrand);
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            _db.MaxioPlanClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            if (ex.UpstreamStatus == 422 && ex.Message.Contains("handle", StringComparison.OrdinalIgnoreCase))
                throw new BillingException(409, "A plan with that name already exists for that brand: " + ex.Message);
            throw;
        }
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
            throw new BillingException(400, "currency is required and must be a three-letter ISO code.");
        if (price is null || price <= 0)
            throw new BillingException(400, "price is required and must be positive.");
        if (price != decimal.Truncate(price.Value))
            throw new BillingException(422, "price must be a whole number of the currency's units.");
        currency = currency.Trim().ToUpperInvariant();

        var product = (await Call(t => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t), ct)).Product;
        var brands = await _db.CatalogBrands.AsNoTracking().Select(b => b.Brand).ToListAsync(ct);
        if (product.ArchivedAt is not null || !brands.Any(b => string.Equals(b, product.ProductFamily?.Name, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(404, $"Plan {planId} does not exist.");
        if (product.DefaultProductPricePointId is null)
            throw new BillingException(422, "The plan has no price point to add a currency price to.");

        var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the site's own currency; plans are already priced in it.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is not a currency this shop is set up to bill in.");

        var pricePointId = product.DefaultProductPricePointId.Value;
        var claim = await ClaimCurrencyAsync(planId, currency, ct);
        try
        {
            try
            {
                await Call(t => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[]
                        {
                            new CreateProductCurrencyPrice { Currency = currency, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline },
                        },
                    },
                }, NoRetry, t), ct);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                if (!await HasCurrencyPriceAsync(planId, pricePointId, currency, ct))
                    throw new BillingException(503, "Maxio did not confirm the currency price; its outcome is unknown. Try again shortly.", outcomeUnknown: true, inner: ex);
            }
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            _db.MaxioCurrencyPriceClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        var stored = await ReadCurrencyPriceAsync(planId, pricePointId, currency, ct);
        return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = stored?.Price is { } p ? (decimal)p : price.Value, FormattedPrice = stored?.FormattedPrice };
    }

    public async Task<NextBillingDto> SetNextBillingDateAsync(int subscriptionId, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a calendar date formatted YYYY-MM-DD.");

        var link = await _db.MaxioSubscriptionLinks.AsNoTracking().FirstOrDefaultAsync(l => l.MaxioSubscriptionId == subscriptionId, ct)
            ?? throw new BillingException(404, $"Subscription {subscriptionId} does not exist.");

        var sub = (await Call(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct)).Subscription
            ?? throw new BillingException(502, "Maxio did not return the subscription.");
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription that is {Describe(sub.State)} is not billed, so it has no next billing date to set.");

        // Maxio reports its timestamps in the site's offset; send the new date in the same offset, at noon.
        var offset = (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (target <= DateTimeOffset.UtcNow)
            throw new BillingException(422, "The next billing date must be in the future.");

        try
        {
            await Call(t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
            }, NoRetry, t), ct);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            // settled below by re-reading what Maxio holds
        }

        var after = (await Call(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct)).Subscription
            ?? throw new BillingException(502, "Maxio did not return the subscription.");
        var billedAt = after.NextAssessmentAt ?? after.CurrentPeriodEndsAt;
        if (billedAt is null || DateOnly.FromDateTime(billedAt.Value.DateTime) != day)
        {
            var actual = billedAt is null ? "unknown" : DateOnly.FromDateTime(billedAt.Value.DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            throw new BillingException(409, $"Maxio did not apply the date; the subscription will next be billed on {actual}.");
        }

        return new NextBillingDto { SubscriptionId = subscriptionId, NextBillingAt = billedAt.Value };
    }

    // ------------------------------------------------------------------------------------------------
    // Ownership, customers and claims
    // ------------------------------------------------------------------------------------------------

    private async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        var user = string.IsNullOrEmpty(name) ? null : await _users.FindByNameAsync(name);
        return user ?? throw new BillingException(401, "The signed-in user no longer exists.");
    }

    private async Task<MaxioSubscriptionLink> RequireOwnedAsync(string userId, int subscriptionId, CancellationToken ct) =>
        await _db.MaxioSubscriptionLinks.FirstOrDefaultAsync(l => l.UserId == userId && l.MaxioSubscriptionId == subscriptionId, ct)
        ?? throw new BillingException(404, $"Subscription {subscriptionId} does not exist.");

    private async Task<Subscription> ReadOwnedSubscriptionAsync(string userId, int subscriptionId, CancellationToken ct)
    {
        var sub = (await Call(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct)).Subscription
            ?? throw new BillingException(502, "Maxio did not return the subscription.");

        // second check: the subscription must belong to this user's Maxio customer
        var customer = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId, ct);
        if (customer?.MaxioCustomerId is null || sub.Customer?.Id != customer.MaxioCustomerId)
            throw new BillingException(404, $"Subscription {subscriptionId} does not exist.");
        return sub;
    }

    private async Task<(MaxioSubscriptionLink Link, Subscription Sub, ApplicationUser User)> LoadAsync(ClaimsPrincipal principal, int subscriptionId, CancellationToken ct)
    {
        var user = await ResolveUserAsync(principal);
        var link = await RequireOwnedAsync(user.Id, subscriptionId, ct);
        var sub = await ReadOwnedSubscriptionAsync(user.Id, subscriptionId, ct);
        return (link, sub, user);
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var link = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(c => c.UserId == user.Id, ct);
        if (link?.MaxioCustomerId is { } known) return known;

        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email : user.UserName;
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            throw new BillingException(422, "The account has no email address, which billing requires.");

        if (link is null)
        {
            // claim: the primary key refuses a second claim for the same user
            link = new MaxioCustomerLink { UserId = user.Id };
            _db.MaxioCustomerLinks.Add(link);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException) // SQL Server raises DbUpdateException; the in-memory store an ArgumentException
            {
                _db.Entry(link).State = EntityState.Detached;
                var existing = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == user.Id, ct);
                if (existing?.MaxioCustomerId is { } id) return id;
                throw new BillingException(409, "Your billing profile is being set up; try again in a moment.");
            }
        }
        else
        {
            // an earlier attempt left a claim without a result: settle it from Maxio before doing anything else
            var found = await TryReadCustomerByReferenceAsync(user.Id, ct);
            if (found?.Id is { } foundId)
            {
                link.MaxioCustomerId = foundId;
                await _db.SaveChangesAsync(CancellationToken.None);
                return foundId;
            }
            if (DateTime.UtcNow - link.ClaimedAtUtc < StaleClaimAge)
                throw new BillingException(409, "Your billing profile is being set up; try again in a moment.");
            link.ClaimedAtUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
        }

        var local = email.Split('@')[0];
        try
        {
            Customer created;
            try
            {
                created = (await Call(t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = user.Id },
                    },
                }, NoRetry, t), ct)).Customer ?? throw new BillingException(502, "Maxio did not return the new customer.", outcomeUnknown: true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                created = await TryReadCustomerByReferenceAsync(user.Id, ct)
                    ?? throw new BillingException(503, "Maxio did not confirm your billing profile; try again shortly.", outcomeUnknown: true, inner: ex);
            }

            link.MaxioCustomerId = created.Id;
            await _db.SaveChangesAsync(CancellationToken.None);
            return created.Id ?? throw new BillingException(502, "Maxio did not return a customer id.");
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            _db.MaxioCustomerLinks.Remove(link);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<MaxioSubscriptionLink> ClaimSubscriptionAsync(string userId, string planHandle, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var link = new MaxioSubscriptionLink { UserId = userId, PlanHandle = planHandle, Reference = Guid.NewGuid().ToString("N") };
            _db.MaxioSubscriptionLinks.Add(link);
            try
            {
                await _db.SaveChangesAsync(ct);
                return link;
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException) // SQL Server raises DbUpdateException; the in-memory store an ArgumentException
            {
                _db.Entry(link).State = EntityState.Detached;
            }

            var existing = await _db.MaxioSubscriptionLinks.FirstAsync(l => l.UserId == userId && l.PlanHandle == planHandle, ct);
            if (existing.MaxioSubscriptionId is { } id)
                throw new BillingException(409, $"You already have subscription {id} to that plan.");

            var found = await TryFindByReferenceAsync(existing.Reference, ct);
            if (found?.Id is { } foundId)
            {
                existing.MaxioSubscriptionId = foundId;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw new BillingException(409, $"You already have subscription {foundId} to that plan.");
            }

            if (DateTime.UtcNow - existing.ClaimedAtUtc < StaleClaimAge || attempt == 1)
                throw new BillingException(409, "A subscription to that plan is already being created; try again in a moment.");

            // an abandoned claim that Maxio never saw: release it and claim again
            _db.MaxioSubscriptionLinks.Remove(existing);
            await _db.SaveChangesAsync(CancellationToken.None);
        }

        throw new BillingException(409, "A subscription to that plan is already being created; try again in a moment.");
    }

    private async Task<MaxioPlanClaim> ClaimPlanAsync(string handle, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new MaxioPlanClaim { PlanHandle = handle };
            _db.MaxioPlanClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return claim;
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException) // SQL Server raises DbUpdateException; the in-memory store an ArgumentException
            {
                _db.Entry(claim).State = EntityState.Detached;
            }

            var existing = await _db.MaxioPlanClaims.FirstAsync(c => c.PlanHandle == handle, ct);
            if (existing.MaxioProductId is not null)
                throw new BillingException(409, "A plan with that name already exists for that brand.");

            var found = await TryReadProductByHandleAsync(handle, ct);
            if (found is not null)
            {
                existing.MaxioProductId = found.Id;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw new BillingException(409, "A plan with that name already exists for that brand.");
            }

            if (DateTime.UtcNow - existing.ClaimedAtUtc < StaleClaimAge || attempt == 1)
                throw new BillingException(409, "That plan is already being created; try again in a moment.");

            _db.MaxioPlanClaims.Remove(existing);
            await _db.SaveChangesAsync(CancellationToken.None);
        }

        throw new BillingException(409, "That plan is already being created; try again in a moment.");
    }

    private async Task<MaxioCurrencyPriceClaim> ClaimCurrencyAsync(int productId, string currency, CancellationToken ct)
    {
        var claim = new MaxioCurrencyPriceClaim { MaxioProductId = productId, Currency = currency };
        _db.MaxioCurrencyPriceClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException) // SQL Server raises DbUpdateException; the in-memory store an ArgumentException
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, $"The plan is already priced in {currency}.");
        }
    }

    // ------------------------------------------------------------------------------------------------
    // Maxio helpers
    // ------------------------------------------------------------------------------------------------

    private async Task<int> EnsureFamilyAsync(string brand, CancellationToken ct)
    {
        async Task<int?> FindAsync()
        {
            var families = await Call(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
            return families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f?.Id is not null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        if (await FindAsync() is { } existing) return existing;
        try
        {
            var created = await Call(t => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } },
            }, NoRetry, t), ct);
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio did not return the brand's product family.");
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            return await FindAsync()
                ?? throw new BillingException(503, "Maxio did not confirm the brand's product family; try again shortly.", outcomeUnknown: true, inner: ex);
        }
    }

    private async Task<Subscription> ReactivateAsync(int subscriptionId, CancellationToken ct) =>
        await StateChangeAsync(subscriptionId, t => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                // keep what the shopper still owes instead of silently forgiving it
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, NoRetry, t),
            s => s.State != SubscriptionState.Canceled, ct);

    private async Task ChangeProductAsync(int subscriptionId, string handle, CancellationToken ct)
    {
        try
        {
            await Call(t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } },
            }, NoRetry, t), ct);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var now = (await Call(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct)).Subscription;
            if (!string.Equals(now?.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(503, "Maxio did not confirm the plan change; its outcome is unknown. Check the subscription and try again.", outcomeUnknown: true, inner: ex);
        }
    }

    /// <summary>Runs a state-changing write; on an unknown outcome re-reads the subscription to settle it.</summary>
    private async Task<Subscription> StateChangeAsync(int subscriptionId, Func<CancellationToken, Task<SubscriptionResponse>> write,
        Func<Subscription, bool> landed, CancellationToken ct)
    {
        try
        {
            return (await Call(write, ct)).Subscription
                ?? throw new BillingException(502, "Maxio did not return the subscription.", outcomeUnknown: true);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var now = (await Call(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct)).Subscription;
            if (now is not null && landed(now)) return now;
            throw new BillingException(503, "Maxio did not confirm the change; its outcome is unknown. Check the subscription and try again.", outcomeUnknown: true, inner: ex);
        }
    }

    private async Task<Subscription?> TryFindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await Call(t => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t), ct)).Subscription;
        }
        catch (BillingException ex) when (ex.UpstreamStatus == 404)
        {
            return null;
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            return null;
        }
    }

    private async Task<Customer?> TryReadCustomerByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await Call(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), ct)).Customer;
        }
        catch (BillingException ex) when (ex.UpstreamStatus == 404 || ex.OutcomeUnknown)
        {
            return null;
        }
    }

    private async Task<Product?> TryReadProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await Call(t => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct)).Product;
        }
        catch (BillingException ex) when (ex.UpstreamStatus == 404 || ex.OutcomeUnknown)
        {
            return null;
        }
    }

    private async Task<CurrencyPrice?> ReadCurrencyPriceAsync(int productId, int pricePointId, string currency, CancellationToken ct)
    {
        try
        {
            var pp = (await Call(t => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = productId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: t), ct)).PricePoint;
            return pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }
        catch (BillingException)
        {
            return null;
        }
    }

    private async Task<bool> HasCurrencyPriceAsync(int productId, int pricePointId, string currency, CancellationToken ct) =>
        await ReadCurrencyPriceAsync(productId, pricePointId, currency, ct) is not null;

    // ------------------------------------------------------------------------------------------------
    // One boundary for every SDK failure
    // ------------------------------------------------------------------------------------------------

    private CancellationToken Token(CancellationToken ct)
    {
        if (_budget is null)
        {
            _budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _budget.CancelAfter(RequestBudget);
        }
        return _budget.Token;
    }

    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call(Token(ct));
        }
        catch (ApiException<RawError> ex) { throw Translate(ex.StatusCode, ex.Error.ReadAsString(), ex); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Translate(ex.StatusCode, ex.Error.Match(e => Join(e.Errors), r => r.ReadAsString()), ex); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Translate(ex.StatusCode, ex.Error.Match(e => Join(e.Errors), r => r.ReadAsString()), ex); }
        catch (ApiException<PauseSubscriptionError> ex) { throw Translate(ex.StatusCode, ex.Error.Match(e => Join(e.Errors), r => r.ReadAsString()), ex); }
        catch (ApiException<ResumeSubscriptionError> ex) { throw Translate(ex.StatusCode, ex.Error.Match(e => Join(e.Errors), r => r.ReadAsString()), ex); }
        catch (ApiException<ReactivateSubscriptionError> ex) { throw Translate(ex.StatusCode, ex.Error.Match(e => Join(e.Errors), r => r.ReadAsString()), ex); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Translate(ex.StatusCode, ex.Error.Match(e => Join(e.Errors), r => r.ReadAsString()), ex); }
        catch (ApiException<CreateProductError> ex) { throw Translate(ex.StatusCode, ex.Error.Match(e => Join(e.Errors), r => r.ReadAsString()), ex); }
        catch (ApiException<CreateProductFamilyError> ex) { throw Translate(ex.StatusCode, ex.Error.Match(e => Join(e.Errors), r => r.ReadAsString()), ex); }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the call may have succeeded and its result cannot be read. Otherwise Maxio refused and only the detail was lost.
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new BillingException(502, "Billing returned a response that could not be read.", (int)ex.StatusCode, outcomeUnknown: true, inner: ex);
            throw Translate(ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            // typed errors whose detail is not needed here: carry the status only
            throw Translate(ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(503, "Billing did not answer in time.", outcomeUnknown: true, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(503, "Billing could not be reached.", outcomeUnknown: true, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied.");
            throw new BillingException(502, "Billing is not available right now.", inner: ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && _budget is { IsCancellationRequested: true })
        {
            throw new BillingException(503, "Billing did not answer in time.", outcomeUnknown: true);
        }
    }

    private BillingException Translate(HttpStatusCode status, string? detail, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio answered {Status}: {Detail}", code, detail);
        var reason = string.IsNullOrWhiteSpace(detail) ? null : Trim(detail);

        return code switch
        {
            404 => new BillingException(404, "Billing could not find that resource.", code, inner: inner),
            422 => new BillingException(422, reason is null ? "Billing rejected the request." : "Billing rejected the request: " + reason, code, inner: inner),
            400 => new BillingException(422, reason is null ? "Billing rejected the request." : "Billing rejected the request: " + reason, code, inner: inner),
            401 or 403 => new BillingException(502, "Billing is not available right now.", code, inner: inner),
            429 => new BillingException(503, "Billing is busy; try again shortly.", code, inner: inner),
            >= 400 and < 500 => new BillingException(409, reason is null ? "Billing refused the request." : "Billing refused the request: " + reason, code, inner: inner),
            _ => new BillingException(503, "Billing is not available right now.", code, outcomeUnknown: true, inner: inner),
        };
    }

    private static string Join(IReadOnlyList<string> errors) => string.Join("; ", errors);

    private static string Trim(string s) => s.Length <= 400 ? s : s[..400];

    private static string Describe(SubscriptionState? state) => state?.Value.Replace('_', ' ') ?? "in an unknown state";

    private static SubscriptionDto ToDto(Subscription sub, string planHandle)
    {
        if (sub.BalanceInCents is null)
            throw new BillingException(502, "Billing did not say what is owed on the subscription.");
        return new SubscriptionDto
        {
            SubscriptionId = sub.Id ?? 0,
            PlanHandle = sub.Product?.Handle ?? planHandle,
            PlanName = sub.Product?.Name,
            State = sub.State?.Value,
            Paid = sub.BalanceInCents <= 0,
            BalanceDue = Math.Max(sub.BalanceInCents.Value, 0) / 100m,
            NextBillingAt = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt,
        };
    }

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }
}
