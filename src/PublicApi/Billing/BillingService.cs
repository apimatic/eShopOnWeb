using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All calls to Maxio (the billing system of record) made on behalf of the public API.
/// Every method takes the caller identity from the JWT (passed in by the endpoint), never from a request body.
/// </summary>
public class BillingService
{
    // Collection method used for "subscribe without card details" (invoice, no payment profile).
    private static readonly CollectionMethod NoCardCollectionMethod = CollectionMethod.Remittance;

    private const int MaxPlanPages = 25;
    private const int MaxUsagePages = 10;
    private const int MaxUsageComponents = 20;
    private const int PageSize = 200;

    // Writes are never resent by the SDK (the application owns reconciliation); reads get one retry.
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };
    private static readonly RequestOptions ReadOptions = new() { MaxRetries = 1 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ budget

    /// <summary>One overall budget for a handler, linked to the request's own cancellation.</summary>
    public static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken requestAborted, int seconds = 60)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException((int)HttpStatusCode.GatewayTimeout, "The billing provider did not answer in time.");
        }
    }

    // ------------------------------------------------------------------ plans

    private record OfferedPlan(Product Product, string Brand);

    private static string BrandHandle(int brandId) => $"brand-{brandId}";

    private static bool FamilyMatches(ProductFamily? family, CatalogBrand brand) =>
        family != null &&
        (string.Equals(family.Handle, BrandHandle(brand.Id), StringComparison.OrdinalIgnoreCase) ||
         string.Equals(family.Name, brand.Brand, StringComparison.OrdinalIgnoreCase));

    /// <summary>The plans a shopper may subscribe to: non-archived products in a family of a current catalog brand.</summary>
    private async Task<(List<OfferedPlan> Plans, bool Truncated)> GetOfferedPlansAsync(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var plans = new List<OfferedPlan>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { truncated = true; break; }
            var items = await Translate(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize }, ReadOptions, ct));
            foreach (var item in items)
            {
                var product = item.Product;
                // A plan without a handle cannot be subscribed to by handle.
                if (product.ArchivedAt != null || string.IsNullOrWhiteSpace(product.Handle)) continue;
                var brand = brands.FirstOrDefault(b => FamilyMatches(product.ProductFamily, b));
                if (brand != null) plans.Add(new OfferedPlan(product, brand.Brand));
            }
            if (items.Count < PageSize) break;
        }
        return (plans, truncated);
    }

    private static PlanDto ToDto(OfferedPlan p) => new()
    {
        Id = p.Product.Id ?? 0,
        Handle = p.Product.Handle ?? "",
        Name = p.Product.Name ?? "",
        MonthlyPrice = (p.Product.PriceInCents ?? 0) / 100m,
        Brand = p.Brand,
    };

    public async Task<ListPlansResponse> ListPlansAsync(Guid correlationId, CancellationToken ct)
    {
        var (plans, truncated) = await GetOfferedPlansAsync(ct);
        return new ListPlansResponse(correlationId) { Plans = plans.Select(ToDto).ToList(), Truncated = truncated };
    }

    private async Task<OfferedPlan> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, _) = await GetOfferedPlansAsync(ct);
        return plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ------------------------------------------------------------------ subscriptions (shopper)

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents is null)
            throw new BillingException(502, "The billing provider did not report the subscription balance.");
        var balance = s.BalanceInCents.Value;
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.Value ?? "",
            PlanHandle = s.Product?.Handle ?? "",
            PlanName = s.Product?.Name ?? "",
            Paid = balance <= 0,
            BalanceOwed = balance > 0 ? balance / 100m : 0m,
            NextBillingAt = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
        };
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var response = await Translate(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, ReadOptions, ct));
        return response.Subscription;
    }

    /// <summary>Reads a subscription and refuses (404, same as unknown) when it is not the caller's.</summary>
    private async Task<Subscription> LoadOwnedAsync(int id, string user, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await ReadSubscriptionAsync(id, ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404 || ex.StatusCode == 422)
        {
            throw new BillingException(404, "Subscription not found.", ex);
        }
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(int id, string user, CancellationToken ct) =>
        ToDto(await LoadOwnedAsync(id, user, ct));

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var handle = plan.Product.Handle!;

        // Claim first: a second request for the same shopper and plan is refused by the primary key.
        var claim = new SubscriptionClaim { CustomerReference = user, PlanHandle = handle.ToLowerInvariant(), ClaimedAt = DateTimeOffset.UtcNow };
        _db.SubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "You already subscribed to this plan; restart the subscription instead.", ex);
        }

        try
        {
            var customerId = await EnsureCustomerAsync(user, ct);
            var sub = await Translate(
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = NoCardCollectionMethod,
                        },
                    },
                }, WriteOptions, ct),
                async () =>
                {
                    var existing = await _client.Customers.ListCustomerSubscriptions(
                        new ListCustomerSubscriptionsRequest { CustomerId = customerId }, ReadOptions, ct);
                    return existing.FirstOrDefault(e => string.Equals(e.Subscription.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase));
                });
            return ToDto(sub.Subscription);
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            // The provider refused (or nothing was created): release the claim.
            _db.SubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        try
        {
            var found = await Translate(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = user }, ReadOptions, ct));
            if (found.Customer.Id is int existingId) return existingId;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { }

        var account = await _users.FindByNameAsync(user);
        var email = account?.Email ?? (user.Contains('@') ? user : null);
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(400, "Your account has no e-mail address, which billing requires.");
        var local = email.Split('@')[0];

        var created = await Translate(
            () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = user },
                },
            }, WriteOptions, ct),
            async () => await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, ReadOptions, ct));
        return created.Customer.Id ?? throw new BillingException(502, "The billing provider did not return a customer id.");
    }

    public async Task<SubscriptionDto> PauseAsync(int id, string user, CancellationToken ct)
    {
        await LoadOwnedAsync(id, user, ct);
        var r = await Translate(
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, WriteOptions, ct),
            () => SettleState(id, s => s.State == SubscriptionState.OnHold, ct));
        return ToDto(r.Subscription);
    }

    public async Task<SubscriptionDto> ResumeAsync(int id, string user, CancellationToken ct)
    {
        await LoadOwnedAsync(id, user, ct);
        var r = await Translate(
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, WriteOptions, ct),
            () => SettleState(id, s => s.State != SubscriptionState.OnHold, ct));
        return ToDto(r.Subscription);
    }

    public async Task<SubscriptionDto> CancelAsync(int id, string user, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(id, user, ct);
        if (sub.State == SubscriptionState.Canceled)
            throw new BillingException(409, "The subscription is already cancelled.");
        var r = await Translate(
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, WriteOptions, ct),
            () => SettleState(id, s => s.State == SubscriptionState.Canceled, ct));
        return ToDto(r.Subscription);
    }

    public async Task<SubscriptionDto> RestartAsync(int id, string user, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(id, user, ct);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        return ToDto(await ReactivateAsync(id, ct));
    }

    private async Task<Subscription> ReactivateAsync(int id, CancellationToken ct)
    {
        // PreserveBalance keeps any overdue balance so "paid" stays truthful.
        var r = await Translate(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, WriteOptions, ct),
            () => SettleState(id, s => s.State != SubscriptionState.Canceled, ct));
        return r.Subscription;
    }

    private async Task<SubscriptionResponse?> SettleState(int id, Func<Subscription, bool> reached, CancellationToken ct)
    {
        var read = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, ReadOptions, ct);
        return reached(read.Subscription) ? read : null;
    }

    public async Task<SubscriptionDto> SwitchAsync(int id, string user, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var target = plan.Product.Handle!;
        var sub = await LoadOwnedAsync(id, user, ct);
        if (string.Equals(sub.Product?.Handle, target, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on that plan.");

        var state = sub.State;
        if (state == SubscriptionState.OnHold)
        {
            await Translate(
                () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, WriteOptions, ct),
                () => SettleState(id, s => s.State != SubscriptionState.OnHold, ct));
            return ToDto(await MigrateAsync(id, target, ct));
        }
        if (state == SubscriptionState.Active || state == SubscriptionState.Trialing)
            return ToDto(await MigrateAsync(id, target, ct));

        if (state == SubscriptionState.Canceled || state == SubscriptionState.Unpaid || state == SubscriptionState.TrialEnded)
        {
            // Documented path for a cancelled subscription: change the product, then reactivate on the new plan.
            await Translate(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = target, ProductChangeDelayed = false },
                    },
                }, WriteOptions, ct),
                () => SettleState(id, s => string.Equals(s.Product?.Handle, target, StringComparison.OrdinalIgnoreCase), ct));
            try
            {
                return ToDto(await ReactivateAsync(id, ct));
            }
            catch (BillingException ex)
            {
                throw new BillingException(ex.StatusCode,
                    $"The subscription was moved to plan '{target}' but could not be reactivated: {ex.Message}", ex) { OutcomeUnknown = ex.OutcomeUnknown };
            }
        }

        throw new BillingException(409, $"A subscription in state '{state?.Value}' cannot be switched to another plan.");
    }

    private async Task<Subscription> MigrateAsync(int id, string target, CancellationToken ct)
    {
        var r = await Translate(
            () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = target },
                },
            }, WriteOptions, ct),
            () => SettleState(id, s => string.Equals(s.Product?.Handle, target, StringComparison.OrdinalIgnoreCase), ct));
        return r.Subscription;
    }

    public async Task<UsageResponse> GetUsageAsync(int id, string user, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");
        await LoadOwnedAsync(id, user, ct);

        var components = await Translate(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, ReadOptions, ct));
        var metered = components.Select(c => c.Component)
            .Where(c => c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt == null && c.ComponentId != null)
            .ToList();

        var result = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        if (metered.Count > MaxUsageComponents)
        {
            result.Truncated = true;
            metered = metered.Take(MaxUsageComponents).ToList();
        }

        var since = new DateTimeOffset(day, TimeSpan.Zero);
        foreach (var component in metered)
        {
            var dto = new ComponentUsageDto { ComponentId = component.ComponentId, Name = component.Name, UnitName = component.UnitName };
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) { dto.Truncated = true; result.Truncated = true; break; }
                var usages = await Translate(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = component.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = since.AddDays(1),
                    Page = page,
                    PerPage = PageSize,
                }, ReadOptions, ct));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // The upper bound is inclusive at midnight of the next day: keep only entries created on the day.
                    if (u.CreatedAt is { } created && created.Date != day) continue;
                    string? text = null;
                    if (u.Quantity is { } q)
                    {
                        if (q.TryGetInt(out var i)) { dto.TotalQuantity += i; text = i.ToString(CultureInfo.InvariantCulture); }
                        else if (q.TryGetString(out var s))
                        {
                            text = s;
                            if (decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) dto.TotalQuantity += d;
                        }
                    }
                    dto.Entries.Add(new UsageEntryDto { Id = u.Id, CreatedAt = u.CreatedAt, Memo = u.Memo, Quantity = text });
                }
                if (usages.Count < PageSize) break;
            }
            result.Components.Add(dto);
        }
        return result;
    }

    // ------------------------------------------------------------------ staff

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is null || request.MonthlyPrice < 0) throw new BillingException(400, "monthlyPrice must be a non-negative amount.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");

        var cents = request.MonthlyPrice.Value * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, "monthlyPrice can have at most two decimals.");

        var brand = (await _brands.ListAsync(ct)).FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(400, $"'{request.Brand}' is not a brand in the catalog.");
        var name = request.Name.Trim();
        var slug = new string(name.ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        // Maxio leaves the handle empty unless one is given; the handle is what shoppers subscribe with.
        var handle = $"{slug}-b{brand.Id}";

        var claim = new PlanClaim { BrandId = brand.Id, NormalizedName = name.ToUpperInvariant(), ClaimedAt = DateTimeOffset.UtcNow };
        _db.PlanClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, $"A plan named '{name}' already exists for brand '{brand.Brand}'.", ex);
        }

        try
        {
            var families = await Translate(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), ReadOptions, ct));
            var family = families.Select(f => f.ProductFamily).FirstOrDefault(f => FamilyMatches(f, brand));
            if (family == null)
            {
                var createdFamily = await Translate(
                    () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = BrandHandle(brand.Id) },
                        },
                    }, WriteOptions, ct),
                    async () =>
                    {
                        var list = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), ReadOptions, ct);
                        return list.FirstOrDefault(f => FamilyMatches(f.ProductFamily, brand));
                    });
                family = createdFamily.ProductFamily;
            }

            var familyRef = family.Handle != null ? $"handle:{family.Handle}" : family.Id!.Value.ToString(CultureInfo.InvariantCulture);
            var product = await Translate(
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyRef,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = handle,
                            Description = name,
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        },
                    },
                }, WriteOptions, ct),
                async () =>
                {
                    var (plans, _) = await GetOfferedPlansAsync(ct);
                    var found = plans.FirstOrDefault(p => p.Product.Name == name && FamilyMatches(p.Product.ProductFamily, brand));
                    return found == null ? null : new ProductResponse { Product = found.Product };
                });
            return ToDto(new OfferedPlan(product.Product, brand.Brand));
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            _db.PlanClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !currency.All(char.IsLetter))
            throw new BillingException(400, "currency must be a three-letter ISO code.");
        if (request.Price is null || request.Price <= 0)
            throw new BillingException(400, "price must be greater than zero.");

        // When the site lists its additional currencies, refuse early with the list; otherwise Maxio decides.
        var site = (await Translate(() => _client.Sites.ReadSite(ReadOptions, ct))).Site;
        var allowed = site.NonPrimaryCurrencies;
        if (allowed is { Count: > 0 } && !allowed.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(422, $"'{currency}' is not a currency of the billing site. Available: {string.Join(", ", allowed)}.");

        var (plans, _) = await GetOfferedPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => p.Product.Id == planId)
            ?? throw new BillingException(404, "Plan not found.");
        var pricePointId = plan.Product.DefaultProductPricePointId
            ?? throw new BillingException(409, "The plan has no price point to price in another currency.");

        var pp = (await Translate(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = planId,
            PricePointId = pricePointId,
            CurrencyPrices = true,
        }, ReadOptions, ct))).PricePoint;
        if (pp.Type == PricePointType.Custom)
            throw new BillingException(409, "Custom price points cannot be priced in another currency.");

        var existing = pp.CurrencyPrices?.Where(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList()
                       ?? new List<CurrencyPrice>();

        async Task<CurrencyPricesResponse?> Reread()
        {
            var again = await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true,
            }, ReadOptions, ct);
            var match = again.PricePoint.CurrencyPrices?.Where(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList();
            return match is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = match } : null;
        }

        if (existing.Count > 0)
        {
            var price = (double)request.Price.Value;
            var updates = existing.Where(e => e.Id != null).Select(e => new UpdateCurrencyPrice { Id = e.Id!.Value, Price = price }).ToList();
            await Translate(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = updates },
            }, WriteOptions, ct), Reread);
            return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = request.Price.Value };
        }

        if (request.Price.Value != decimal.Truncate(request.Price.Value))
            throw new BillingException(400, "price must be a whole amount in the currency's major unit.");

        var claim = new CurrencyPriceClaim { ProductPricePointId = pricePointId, Currency = currency, ClaimedAt = DateTimeOffset.UtcNow };
        _db.CurrencyPriceClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, $"A {currency} price for this plan is already being set; try again.", ex);
        }

        try
        {
            var prices = new List<CreateProductCurrencyPrice>
            {
                new() { Currency = currency, Price = (int)request.Price.Value, Role = CurrencyPriceRole.Baseline },
            };
            if (pp.TrialPriceInCents is > 0) prices.Add(new() { Currency = currency, Price = (int)request.Price.Value, Role = CurrencyPriceRole.Trial });
            if (pp.InitialChargeInCents is > 0) prices.Add(new() { Currency = currency, Price = (int)request.Price.Value, Role = CurrencyPriceRole.Initial });
            await Translate(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest { CurrencyPrices = prices },
            }, WriteOptions, ct), Reread);
            return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = request.Price.Value };
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            _db.CurrencyPriceClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");
        if (day.Date < DateTime.UtcNow.Date)
            throw new BillingException(400, "date cannot be in the past.");

        Subscription current;
        try { current = await ReadSubscriptionAsync(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 422) { throw new BillingException(404, "Subscription not found.", ex); }

        // Noon in the site's time zone, so the calendar date survives any offset conversion.
        var offset = current.CurrentPeriodEndsAt?.Offset ?? current.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(day.Date.AddHours(12), offset);

        bool OnDay(Subscription s) =>
            (s.NextAssessmentAt?.Date == day.Date) || (s.CurrentPeriodEndsAt?.Date == day.Date);

        var updated = await Translate(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
            }, WriteOptions, ct),
            () => SettleState(id, OnDay, ct));

        // The update response does not echo the date: confirm by reading it back.
        var read = await ReadSubscriptionAsync(id, ct);
        if (!OnDay(read))
            throw new BillingException(502, "The billing provider accepted the request but the next billing date did not change.");
        return ToDto(read);
    }

    // ------------------------------------------------------------------ error translation

    private static string? Describe(ApiException ex) => ex switch
    {
        ApiException<RawError> e => Trim(e.Error.ReadAsString()),
        ApiException<CreateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
        ApiException<UpdateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
        ApiException<PauseSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
        ApiException<ResumeSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
        ApiException<ReactivateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
        ApiException<MigrateSubscriptionProductError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
        ApiException<CreateProductError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
        ApiException<CreateProductFamilyError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
        ApiException<CreateProductCurrencyPricesError> e => Map(e.Error.TryGetErrorArrayMapResponse1(out var b) ? b : null),
        ApiException<UpdateProductCurrencyPricesError> e => Map(e.Error.TryGetErrorArrayMapResponse1(out var b) ? b : null),
        _ => null,
    };

    private static string? List(ErrorListResponse1? b) => b == null ? null : Trim(string.Join("; ", b.Errors));
    private static string? Map(ErrorArrayMapResponse1? b) =>
        b?.Errors == null ? null : Trim(string.Join("; ", b.Errors.Select(kv => $"{kv.Key}: {string.Join(", ", Messages(kv.Value).Distinct())}")));

    private static IEnumerable<string> Messages(System.Text.Json.JsonElement e) =>
        e.ValueKind == System.Text.Json.JsonValueKind.Array
            ? e.EnumerateArray().Select(x => x.ToString())
            : new[] { e.ToString() };
    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : (s.Length > 400 ? s[..400] : s);

    /// <summary>
    /// Runs one SDK call and converts every SDK failure to a <see cref="BillingException"/>.
    /// For a write, <paramref name="settle"/> re-reads provider state when the connection failed after
    /// the provider may have acted; a non-null result means the write landed.
    /// </summary>
    private async Task<T> Translate<T>(Func<Task<T>> call, Func<Task<T?>>? settle = null) where T : class
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var detail = Describe(ex);
            _logger.LogWarning("Maxio {Method} {Status}: {Detail}", ex.Method, status, detail);
            var message = detail ?? "The billing provider refused the request.";
            if (ex is ResponseDeserializationException)
                throw new BillingException(502, "The billing provider returned a response that could not be processed.", ex) { OutcomeUnknown = status is >= 200 and < 300 };
            throw status switch
            {
                404 => new BillingException(404, message, ex),
                409 => new BillingException(409, message, ex),
                400 or 422 => new BillingException(422, message, ex),
                401 or 403 => new BillingException(502, "The billing provider rejected the application's credentials.", ex),
                429 => new BillingException(503, "The billing provider is busy; try again shortly.", ex),
                >= 400 and < 500 => new BillingException(422, message, ex),
                _ => new BillingException(502, "The billing provider failed to process the request.", ex),
            };
        }
        catch (SdkConnectionException ex)
        {
            if (settle != null)
            {
                try
                {
                    var found = await settle();
                    if (found != null) return found;
                }
                catch (Exception inner) when (inner is not OperationCanceledException)
                {
                    _logger.LogWarning(inner, "Could not settle the outcome of a Maxio write.");
                }
            }
            _logger.LogError(ex, "Maxio call failed without an answer.");
            throw new BillingException(ex is SdkTimeoutException ? 504 : 503,
                settle != null
                    ? "The billing provider did not answer; the change may or may not have been applied. Check the subscription and retry."
                    : "The billing provider is unreachable.", ex)
            { OutcomeUnknown = settle != null };
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied.");
            throw new BillingException(502, "The billing provider is not available.", ex);
        }
    }
}
