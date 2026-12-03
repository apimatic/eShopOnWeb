using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioSubscriptionResponse = MaxioAdvancedBilling.Models.SubscriptionResponse;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio calls of the billing endpoints. Maxio is the system of record; nothing here is stubbed.
/// </summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IAppLogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient maxio, IReadRepository<CatalogBrand> brands, CatalogContext db,
        UserManager<ApplicationUser> users, IAppLogger<BillingService> logger)
    {
        _maxio = maxio;
        _brands = brands;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ───────────────────────── plans ─────────────────────────

    private sealed record OfferedPlan(Product Product, string Brand);

    /// <summary>The plans this shop offers: non-archived products in a product family named after a catalog brand.</summary>
    private async Task<List<OfferedPlan>> OfferedPlansAsync(CancellationToken ct)
    {
        var brandNames = (await _brands.ListAsync(ct)).Select(b => b.Brand).ToList();
        var families = await Run(() => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        var result = new List<OfferedPlan>();
        foreach (var f in families.Select(x => x.ProductFamily).Where(x => x?.Id != null && x.ArchivedAt == null))
        {
            var brand = brandNames.FirstOrDefault(b => string.Equals(b, f!.Name, StringComparison.OrdinalIgnoreCase));
            if (brand == null) continue;
            var products = await ListFamilyProductsAsync(f!.Id!.Value, ct);
            result.AddRange(products.Where(p => p.ArchivedAt == null).Select(p => new OfferedPlan(p, brand)));
        }
        return result;
    }

    private async Task<List<Product>> ListFamilyProductsAsync(int familyId, CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages)
                throw new BillingException(502, "Too many plans to list completely; refusing to return a partial list.");
            var items = await Run(() => _maxio.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Page = page,
                PerPage = PageSize,
            }, cancellationToken: ct));
            all.AddRange(items.Select(i => i.Product));
            if (items.Count < PageSize) break;
        }
        return all;
    }

    private static PlanDto ToDto(OfferedPlan p) => new()
    {
        Id = p.Product.Id ?? 0,
        Handle = p.Product.Handle ?? string.Empty,
        Name = p.Product.Name ?? string.Empty,
        Brand = p.Brand,
        MonthlyPrice = (p.Product.PriceInCents ?? 0) / 100m,
        Interval = p.Product.Interval,
        IntervalUnit = p.Product.IntervalUnit?.Value,
    };

    public Task<List<PlanDto>> ListPlansAsync(CancellationToken ct)
        => Bounded(async t => (await OfferedPlansAsync(t)).Select(ToDto).ToList(), ct);

    private async Task<OfferedPlan> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var plan = (await OfferedPlansAsync(ct)).FirstOrDefault(p => string.Equals(p.Product.Handle, handle.Trim(), StringComparison.Ordinal));
        return plan ?? throw new BillingException(400, $"'{handle}' is not a plan this shop offers.");
    }

    // ───────────────────────── customers & ownership ─────────────────────────

    private async Task<int?> FindCustomerIdAsync(string shopper, CancellationToken ct)
    {
        try
        {
            var c = await _maxio.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct);
            return c.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    private async Task<int> EnsureCustomerAsync(string shopper, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(shopper, ct);
        if (existing != null) return existing.Value;

        var user = await _users.FindByNameAsync(shopper);
        var email = user?.Email ?? shopper;
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : "Shopper";
        var last = parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : "Shopper";

        return await Claimed($"customer:{shopper}", async () =>
        {
            var again = await FindCustomerIdAsync(shopper, ct);
            if (again != null) return again.Value;
            var created = await Run(() => _maxio.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = shopper },
                },
            }, cancellationToken: ct), async () =>
            {
                var id = await FindCustomerIdAsync(shopper, ct);
                return id == null ? null : new CustomerResponse { Customer = new Customer { Id = id } };
            });
            return created.Customer.Id ?? throw new BillingException(502, "Maxio returned a customer without an id.");
        }, ct);
    }

    private async Task<List<Subscription>> ShopperSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await Run(() => _maxio.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        return list.Select(s => s.Subscription).Where(s => s != null).Select(s => s!).ToList();
    }

    /// <summary>The subscription must be one of the signed-in shopper's; anything else is a 404.</summary>
    private async Task OwnedSubscriptionAsync(string shopper, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(shopper, ct);
        if (customerId != null)
        {
            var mine = await ShopperSubscriptionsAsync(customerId.Value, ct);
            if (mine.Any(s => s.Id == subscriptionId)) return;
        }
        throw new BillingException(404, $"Subscription {subscriptionId} was not found.");
    }

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value ?? string.Empty,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
    };

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        var r = await Run(() => _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    // ───────────────────────── subscribe ─────────────────────────

    public Task<SubscriptionDto> SubscribeAsync(string shopper, string? planHandle, CancellationToken ct) => Bounded(async t =>
    {
        var plan = await RequireOfferedPlanAsync(planHandle, t);
        var customerId = await EnsureCustomerAsync(shopper, t);

        var live = (await ShopperSubscriptionsAsync(customerId, t))
            .Any(s => s.Product?.Handle == plan.Product.Handle && s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired);
        if (live)
            throw new BillingException(409, $"You already have a subscription to plan '{plan.Product.Handle}'.");

        return await Claimed($"subscribe:{shopper}:{plan.Product.Handle}", async () =>
        {
            // Card-less sign-up: the customer pays invoices. Relationship Invoicing sites accept 'remittance', others 'invoice'.
            var site = await Run(() => _maxio.Sites.ReadSite(cancellationToken: t));
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var created = await Run(() => _maxio.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Product.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                    },
                },
            }, cancellationToken: t), async () =>
            {
                var match = (await ShopperSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => s.Product?.Handle == plan.Product.Handle && s.State != SubscriptionState.Canceled);
                return match == null ? null : new MaxioSubscriptionResponse { Subscription = match };
            });
            return ToDto(created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription."));
        }, t);
    }, ct);

    // ───────────────────────── read ─────────────────────────

    public Task<SubscriptionDto> GetAsync(string shopper, int id, CancellationToken ct) => Bounded(async t =>
    {
        await OwnedSubscriptionAsync(shopper, id, t);
        var sub = await ReadAsync(id, t);
        var dto = ToDto(sub);
        dto.Paid = await IsPaidAsync(sub, t);
        return dto;
    }, ct);

    /// <summary>Paid = nothing owed: no outstanding balance and no open invoice with an amount due.</summary>
    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if ((sub.BalanceInCents ?? 0) > 0) return false;
        decimal due = 0;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages)
                throw new BillingException(502, "Too many invoices to total completely; refusing to guess.");
            var invoices = await Run(() => _maxio.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PageSize,
            }, cancellationToken: ct));
            foreach (var inv in invoices.Invoices)
                if (inv.SubscriptionId == sub.Id && decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
                    due += d;
            if (invoices.Invoices.Count < PageSize) break;
        }
        return due <= 0;
    }

    // ───────────────────────── pause / resume / cancel / restart ─────────────────────────

    private Task<SubscriptionDto> StateChangeAsync(string shopper, int id, string op, SubscriptionState[] allowed, SubscriptionState target,
        Func<CancellationToken, Task<MaxioSubscriptionResponse>> call, CancellationToken ct) => Bounded(async t =>
    {
        await OwnedSubscriptionAsync(shopper, id, t);
        return await Claimed($"sub:{id}:{op}", async () =>
        {
            var current = await ReadAsync(id, t);
            if (current.State == target) return ToDto(current);
            if (current.State == null || !allowed.Contains(current.State))
                throw new BillingException(409, $"Cannot {op} a subscription that is {current.State?.Value}.");
            try
            {
                var r = await Run(() => call(t), async () =>
                {
                    var s = await ReadAsync(id, t);
                    return s.State == target ? new MaxioSubscriptionResponse { Subscription = s } : null;
                });
                return ToDto(r.Subscription ?? await ReadAsync(id, t));
            }
            catch (BillingException be) when (be.StatusCode == 422)
            {
                // The SDK resends PUT/DELETE; a resent state change is refused. Report the real state if it is the target.
                var s = await ReadAsync(id, t);
                if (s.State == target) return ToDto(s);
                throw;
            }
        }, t);
    }, ct);

    public Task<SubscriptionDto> PauseAsync(string shopper, int id, CancellationToken ct) =>
        StateChangeAsync(shopper, id, "pause", new[] { SubscriptionState.Active }, SubscriptionState.OnHold,
            t => _maxio.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);

    public Task<SubscriptionDto> ResumeAsync(string shopper, int id, CancellationToken ct) =>
        StateChangeAsync(shopper, id, "resume", new[] { SubscriptionState.OnHold }, SubscriptionState.Active,
            t => _maxio.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);

    public Task<SubscriptionDto> CancelAsync(string shopper, int id, CancellationToken ct) =>
        StateChangeAsync(shopper, id, "cancel",
            new[] { SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.OnHold, SubscriptionState.PastDue, SubscriptionState.SoftFailure, SubscriptionState.Unpaid, SubscriptionState.TrialEnded, SubscriptionState.Assessing, SubscriptionState.Pending },
            SubscriptionState.Canceled,
            t => _maxio.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);

    public Task<SubscriptionDto> RestartAsync(string shopper, int id, CancellationToken ct) => Bounded(async t =>
    {
        await OwnedSubscriptionAsync(shopper, id, t);
        return await Claimed($"sub:{id}:restart", async () =>
        {
            var current = await ReadAsync(id, t);
            if (current.State != SubscriptionState.Canceled)
                throw new BillingException(409, $"Only a canceled subscription can be restarted; this one is {current.State?.Value}.");
            try
            {
                var r = await Run(() => _maxio.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
                }, cancellationToken: t), async () =>
                {
                    var s = await ReadAsync(id, t);
                    return s.State != SubscriptionState.Canceled ? new MaxioSubscriptionResponse { Subscription = s } : null;
                });
                return ToDto(r.Subscription ?? await ReadAsync(id, t));
            }
            catch (BillingException be) when (be.StatusCode == 422)
            {
                var s = await ReadAsync(id, t);
                if (s.State != SubscriptionState.Canceled) return ToDto(s);
                throw;
            }
        }, t);
    }, ct);

    // ───────────────────────── switch plan ─────────────────────────

    public Task<SubscriptionDto> SwitchAsync(string shopper, int id, string? planHandle, CancellationToken ct) => Bounded(async t =>
    {
        await OwnedSubscriptionAsync(shopper, id, t);
        var plan = await RequireOfferedPlanAsync(planHandle, t);
        return await Claimed($"sub:{id}:switch", async () =>
        {
            var current = await ReadAsync(id, t);
            if (current.Product?.Handle == plan.Product.Handle)
                throw new BillingException(409, "The subscription is already on that plan.");

            async Task<MaxioSubscriptionResponse?> Settle()
            {
                var s = await ReadAsync(id, t);
                return s.Product?.Handle == plan.Product.Handle ? new MaxioSubscriptionResponse { Subscription = s } : null;
            }

            if (current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing)
            {
                await Run(() => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Product.Handle },
                    },
                }, cancellationToken: t), Settle);
            }
            else
            {
                // Migration is refused for other states (canceled included); change the product on the subscription itself.
                await Run(() => _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = plan.Product.Handle },
                    },
                }, cancellationToken: t), Settle);
            }

            // Success is what Maxio now holds, not the HTTP status.
            var after = await ReadAsync(id, t);
            if (after.Product?.Handle != plan.Product.Handle)
                throw new BillingException(422, "Maxio did not move the subscription to the new plan.");
            return ToDto(after);
        }, t);
    }, ct);

    // ───────────────────────── usage ─────────────────────────

    public Task<UsageResponse> UsageAsync(string shopper, int id, string? date, Guid correlationId, CancellationToken ct) => Bounded(async t =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        await OwnedSubscriptionAsync(shopper, id, t);

        var from = new DateTimeOffset(day, TimeSpan.Zero);
        var until = from.AddDays(1);
        var components = await Run(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));
        var response = new UsageResponse(correlationId) { SubscriptionId = id, Date = date! };
        foreach (var comp in components.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = comp!.ComponentId!.Value;
            decimal total = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages)
                    throw new BillingException(502, "Too much usage to total completely; refusing to return a partial sum.");
                var usages = await Run(() => _maxio.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = from,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: t));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u.CreatedAt is { } at && (at < from || at >= until)) continue;
                    total += QuantityOf(u.Quantity);
                }
                if (usages.Count < PageSize) break;
            }
            response.Components.Add(new UsageLine { ComponentId = componentId, ComponentName = comp.Name, Quantity = total });
            response.TotalQuantity += total;
        }
        return response;
    }, ct);

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ───────────────────────── staff: plans ─────────────────────────

    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest req, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "A plan name is required.");
        if (string.IsNullOrWhiteSpace(req.Brand)) throw new BillingException(400, "A brand is required.");
        if (req.MonthlyPrice is null or <= 0 || decimal.Round(req.MonthlyPrice.Value, 2) != req.MonthlyPrice.Value)
            throw new BillingException(400, "MonthlyPrice must be positive with at most two decimals.");

        var brands = (await _brands.ListAsync(t)).Select(b => b.Brand).ToList();
        var brand = brands.FirstOrDefault(b => string.Equals(b, req.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null)
            throw new BillingException(400, $"'{req.Brand}' is not a brand in the catalog. Brands: {string.Join(", ", brands)}.");

        var name = req.Name!.Trim();
        var handle = Slug(brand) + "-" + Slug(name);
        var cents = (long)decimal.Round(req.MonthlyPrice!.Value * 100m);

        return await Claimed($"plan:{handle}", async () =>
        {
            var familyId = await EnsureFamilyAsync(brand, t);

            async Task<ProductResponse?> Settle()
            {
                var found = (await ListFamilyProductsAsync(familyId, t)).FirstOrDefault(p => p.Handle == handle);
                return found == null ? null : new ProductResponse { Product = found };
            }

            if (await Settle() != null)
                throw new BillingException(409, $"A plan '{name}' already exists for brand '{brand}'.");

            var created = await Run(() => _maxio.Products.CreateProduct(new CreateProductRequest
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
                    },
                },
            }, cancellationToken: t), Settle);
            return ToDto(new OfferedPlan(created.Product, brand));
        }, t);
    }, ct);

    private async Task<int> EnsureFamilyAsync(string brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var families = await Run(() => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            return families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f?.Id != null && f.ArchivedAt == null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }
        var id = await Find();
        if (id != null) return id.Value;
        var created = await Run(() => _maxio.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
        {
            Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand, Handle = Slug(brand) } },
        }, cancellationToken: ct), async () =>
        {
            var found = await Find();
            return found == null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = found } };
        });
        return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned a product family without an id.");
    }

    private static string Slug(string s)
    {
        var chars = s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        return string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    // ───────────────────────── staff: currency price ─────────────────────────

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest req, CancellationToken ct) => Bounded(async t =>
    {
        var currency = req.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3) throw new BillingException(400, "Currency must be a 3-letter code.");
        if (req.Price is null or <= 0) throw new BillingException(400, "Price must be positive.");
        var price = req.Price.Value;

        var plan = (await OfferedPlansAsync(t)).FirstOrDefault(p => p.Product.Id == planId)
            ?? throw new BillingException(404, $"Plan {planId} was not found.");
        var pricePointId = plan.Product.DefaultProductPricePointId
            ?? throw new BillingException(422, "The plan has no default price point.");

        var site = await Run(() => _maxio.Sites.ReadSite(cancellationToken: t));
        var allowed = site.Site.NonPrimaryCurrencies ?? new List<string>();
        if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"'{currency}' is not a currency this site can price in. Available: {string.Join(", ", allowed)}.");

        return await Claimed($"currency:{pricePointId}:{currency}", async () =>
        {
            async Task<CurrencyPrice?> Existing()
            {
                var points = new List<ProductPricePoint>();
                for (var page = 1; ; page++)
                {
                    if (page > MaxPages) throw new BillingException(502, "Too many price points to read completely.");
                    var r = await Run(() => _maxio.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
                    {
                        ProductId = ProductIdModel.Int(planId),
                        CurrencyPrices = true,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: t));
                    points.AddRange(r.PricePoints);
                    if (r.PricePoints.Count < PageSize) break;
                }
                return points.Where(p => p.Id == pricePointId)
                    .SelectMany(p => p.CurrencyPrices ?? new List<CurrencyPrice>())
                    .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            }

            async Task<CurrencyPricesResponse?> SettleCurrency()
            {
                var found = await Existing();
                return found == null ? null : new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice> { found } };
            }

            var existing = await Existing();
            CurrencyPricesResponse result;
            if (existing?.Id != null)
            {
                result = await Run(() => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<UpdateCurrencyPrice> { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price } },
                    },
                }, cancellationToken: t), SettleCurrency);
            }
            else
            {
                if (decimal.Truncate(price) != price)
                    throw new BillingException(400, "A new currency price must be a whole number.");
                result = await Run(() => _maxio.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new CreateProductCurrencyPrice { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline },
                        },
                    },
                }, cancellationToken: t), SettleCurrency);
            }

            var cp = result.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto { Currency = currency, FormattedPrice = cp?.FormattedPrice, Price = cp?.Price };
        }, t);
    }, ct);

    // ───────────────────────── staff: next billing date ─────────────────────────

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) => Bounded(async t =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        if (day.Date <= DateTime.UtcNow.Date)
            throw new BillingException(400, "The next billing date must be in the future.");

        return await Claimed($"sub:{id}:nextbilling", async () =>
        {
            await ReadAsync(id, t); // 404 when Maxio has no such subscription
            var at = new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, TimeSpan.Zero);
            await Run(() => _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: t), async () =>
            {
                var s = await ReadAsync(id, t);
                return s.CurrentPeriodEndsAt?.UtcDateTime.Date == day.Date
                    ? new MaxioSubscriptionResponse { Subscription = s } : null;
            });
            var after = await ReadAsync(id, t);
            if (after.CurrentPeriodEndsAt?.UtcDateTime.Date != day.Date)
                throw new BillingException(422, "Maxio did not set the requested next billing date.");
            return ToDto(after);
        }, t);
    }, ct);

    // ───────────────────────── plumbing ─────────────────────────

    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(MaxioSettings.CallBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing did not answer in time.");
        }
    }

    /// <summary>Claim → work → release. The store's primary key refuses a second concurrent claim.</summary>
    private async Task<T> Claimed<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        await ClaimAsync(key, ct);
        try
        {
            return await work();
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }

    private async Task ClaimAsync(string key, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _db.MaxioClaims.Add(new MaxioClaim { ClaimKey = key, ClaimedAt = DateTimeOffset.UtcNow });
                await _db.SaveChangesAsync(ct);
                return;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.ChangeTracker.Clear();
                var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
                // A claim that was never released (crash) expires.
                if (existing != null && existing.ClaimedAt < DateTimeOffset.UtcNow.AddMinutes(-5) && attempt == 0)
                {
                    _db.MaxioClaims.Remove(existing);
                    await _db.SaveChangesAsync(ct);
                    continue;
                }
                throw new BillingException(409, "The same operation is already in progress. Try again shortly.", ex);
            }
        }
    }

    private async Task ReleaseAsync(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
            if (claim != null)
            {
                _db.MaxioClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Could not release claim: {ex.GetType().Name}"); // it expires on its own
        }
    }

    /// <summary>
    /// One call to Maxio, with the single translation of SDK failures into <see cref="BillingException"/>.
    /// <paramref name="settle"/> re-reads Maxio when a write's outcome is unknown (connection failure/timeout).
    /// </summary>
    private async Task<T> Run<T>(Func<Task<T>> call, Func<Task<T?>>? settle = null) where T : class
    {
        try
        {
            return await call();
        }
        catch (SdkConnectionException ex) when (settle != null)
        {
            T? settled = null;
            try { settled = await settle(); }
            catch (Exception inner) when (inner is SdkException || inner is BillingException) { }
            if (settled != null) return settled;
            _logger.LogWarning("Maxio write outcome unknown after a connection failure.");
            throw new BillingException(502, "The outcome of the change is unknown; check the subscription before retrying.", ex);
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    private BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                _logger.LogWarning($"Maxio answered {status}");
                if (status is 401 or 403) return new BillingException(502, "Billing is temporarily unavailable.", ex);
                if (status == 429) return new BillingException(503, "Billing is busy; try again shortly.", ex);
                if (status is >= 400 and < 500)
                    return new BillingException(status, ReasonOf(api) ?? $"Maxio rejected the request (HTTP {status}).", ex);
                return new BillingException(502, "Billing is temporarily unavailable.", ex);
            }
            case SdkTimeoutException:
                return new BillingException(504, "Billing did not answer in time.", ex);
            case SdkConnectionException:
                return new BillingException(502, "Billing is unreachable.", ex);
            default:
                _logger.LogWarning($"Maxio call failed: {ex.GetType().Name}");
                return new BillingException(502, "Billing is temporarily unavailable.", ex);
        }
    }

    private static string? Join(IReadOnlyList<string>? errors) => errors == null || errors.Count == 0 ? null : string.Join("; ", errors);

    private static string? ReasonOf(ApiException ex) => ex switch
    {
        ApiException<CreateProductFamilyError> e when e.Error.TryGetErrorListResponse1(out var b) => Join(b.Errors),
        ApiException<CreateProductError> e when e.Error.TryGetErrorListResponse1(out var b) => Join(b.Errors),
        ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var b) => Join(b.Errors),
        ApiException<UpdateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var b) => Join(b.Errors),
        ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponse1(out var b) => Join(b.Errors),
        ApiException<PauseSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var b) => Join(b.Errors),
        ApiException<ResumeSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var b) => Join(b.Errors),
        ApiException<ReactivateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var b) => Join(b.Errors),
        ApiException<ListProductsForProductFamilyError> e when e.Error.TryGetString(out var s) => s,
        ApiException<CreateProductCurrencyPricesError> e when e.Error.TryGetErrorArrayMapResponse1(out var b) =>
            b.Errors == null ? null : string.Join("; ", b.Errors.Select(kv => $"{kv.Key}: {kv.Value}")),
        ApiException<UpdateProductCurrencyPricesError> e when e.Error.TryGetErrorArrayMapResponse1(out var b) =>
            b.Errors == null ? null : string.Join("; ", b.Errors.Select(kv => $"{kv.Key}: {kv.Value}")),
        _ => null,
    };
}
