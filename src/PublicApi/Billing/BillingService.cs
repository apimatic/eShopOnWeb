using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Fronts every Maxio call of the billing endpoints: ownership, claims, the total time budget and error mapping.
/// </summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListDto> ListPlansAsync(CancellationToken ct) =>
        Budget(ct, async t =>
        {
            var (products, truncated) = await ListProductsAsync(t);
            var brands = await BrandNamesAsync(t);
            return new PlanListDto { Plans = products.Select(p => ToPlan(p, brands)).ToList(), Truncated = truncated };
        });

    private async Task<(List<Product> Products, bool Truncated)> ListProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await MaxioErrors.RunAsync(() => _client.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct), _logger, "ListProducts");
            var products = batch.Select(b => b.Product).Where(p => p != null).Cast<Product>().ToList();
            if (batch.Count == 0) { return (all, false); }
            all.AddRange(products);
            if (batch.Count < PageSize) { return (all, false); }
        }
        return (all, true);
    }

    private async Task<Product> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new BillingException(400, "planHandle is required.");
        }
        var (products, truncated) = await ListProductsAsync(ct);
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (match == null)
        {
            if (truncated) { throw new BillingException(503, "The plan list is incomplete; try again later."); }
            throw new BillingException(400, $"'{handle}' is not a plan that can be subscribed to.");
        }
        return match;
    }

    private async Task<Dictionary<int, string>> BrandNamesAsync(CancellationToken ct) =>
        await _db.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, ct);

    private static PlanDto ToPlan(Product p, Dictionary<int, string> brands)
    {
        string? brand = null;
        var fh = p.ProductFamily?.Handle;
        if (fh != null && fh.StartsWith(FamilyPrefix, StringComparison.Ordinal)
            && int.TryParse(fh[FamilyPrefix.Length..], out var brandId) && brands.TryGetValue(brandId, out var name))
        {
            brand = name;
        }
        return new PlanDto
        {
            Id = p.Id ?? 0,
            Handle = p.Handle ?? string.Empty,
            Name = p.Name ?? string.Empty,
            MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
            Interval = p.Interval,
            IntervalUnit = p.IntervalUnit?.ToString(),
            Brand = brand
        };
    }

    private const string FamilyPrefix = "eshop-brand-";

    // -------------------------------------------------------- subscriptions

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct) =>
        Budget(ct, async t =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, t);
            var claim = await ClaimAsync($"subscription:{user}:{plan.Handle}", "already subscribing to this plan; try again shortly");
            try
            {
                await EnsureCustomerAsync(user, t);
                var site = await MaxioErrors.RunAsync(() => _client.Sites.ReadSite(cancellationToken: t), _logger, "ReadSite");
                // No card details: collect by invoice / remittance (automatic collection needs a payment profile).
                var collection = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
                SubscriptionResponse created;
                try
                {
                    created = await MaxioErrors.RunAsync(() => _client.Subscriptions.CreateSubscription(
                        new Req.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerReference = user,
                                    PaymentCollectionMethod = collection,
                                    Reference = claim.Reference
                                }
                            }
                        }, cancellationToken: t), _logger, "CreateSubscription");
                }
                catch (BillingException ex) when (MaxioErrors.IsUnknownOutcome(ex) || ex.StatusCode == 504)
                {
                    // The write may have landed: settle it by the reference we sent.
                    var found = await TryFindByReferenceAsync(claim.Reference);
                    if (found == null) { throw; }
                    created = found;
                }
                return ToDto(created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."));
            }
            finally
            {
                await ReleaseAsync(claim);
            }
        });

    private async Task<SubscriptionResponse?> TryFindByReferenceAsync(string reference)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return await MaxioErrors.RunAsync(() => _client.Subscriptions.FindSubscription(
                new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: cts.Token), _logger, "FindSubscription");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not settle the outcome of CreateSubscription for reference {Reference}", reference);
            return null;
        }
    }

    private async Task EnsureCustomerAsync(string user, CancellationToken ct)
    {
        if (await FindCustomerAsync(user, ct)) { return; }

        MaxioClaim claim;
        try
        {
            claim = await ClaimAsync($"customer:{user}", "customer is being created");
        }
        catch (DuplicateException)
        {
            // someone else is creating it: wait for it to appear
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(500, ct);
                if (await FindCustomerAsync(user, ct)) { return; }
            }
            throw;
        }
        try
        {
            var appUser = await _users.FindByNameAsync(user);
            var email = appUser?.Email ?? (user.Contains('@') ? user : $"{user}@example.invalid");
            var first = email.Split('@')[0];
            try
            {
                await MaxioErrors.RunAsync(() => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = user }
                    }
                }, cancellationToken: ct), _logger, "CreateCustomer");
            }
            catch (BillingException ex) when (MaxioErrors.IsUnknownOutcome(ex) || ex.StatusCode == 504)
            {
                if (!await FindCustomerAsync(user, ct)) { throw; }
            }
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    private async Task<bool> FindCustomerAsync(string user, CancellationToken ct)
    {
        try
        {
            await MaxioErrors.RunAsync(() => _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct), _logger, "ReadCustomerByReference");
            return true;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return false;
        }
    }

    public Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken ct) =>
        Budget(ct, async t => ToDto(await OwnedAsync(user, id, t)));

    private async Task<Subscription> OwnedAsync(string user, int id, CancellationToken ct)
    {
        var response = await MaxioErrors.RunAsync(() => _client.Subscriptions.ReadSubscription(
            new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), _logger, "ReadSubscription");
        var sub = response.Subscription;
        if (sub == null || !string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
        {
            // not the caller's: indistinguishable from a missing one
            throw new BillingException(404, "Subscription not found.");
        }
        return sub;
    }

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) =>
        Change(user, id, ct, "PauseSubscription", t => _client.SubscriptionStatus.PauseSubscription(
            new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t));

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) =>
        Change(user, id, ct, "ResumeSubscription", t => _client.SubscriptionStatus.ResumeSubscription(
            new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t));

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) =>
        Change(user, id, ct, "CancelSubscription", t => _client.SubscriptionStatus.CancelSubscription(
            new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id, Body = new CancellationRequest { Subscription = new CancellationOptions() } }, cancellationToken: t));

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) =>
        Change(user, id, ct, "ReactivateSubscription", t => _client.SubscriptionStatus.ReactivateSubscription(
            new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, cancellationToken: t));

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct) =>
        Budget(ct, async t =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, t);
            var sub = await OwnedAsync(user, id, t);
            SubscriptionResponse result;
            if (sub.State == SubscriptionState.Canceled)
            {
                // A canceled subscription cannot be migrated: bring it back first, then move it.
                await MaxioErrors.RunAsync(() => _client.SubscriptionStatus.ReactivateSubscription(
                    new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
                    }, cancellationToken: t), _logger, "ReactivateSubscription");
            }
            result = await MaxioErrors.RunAsync(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                    }
                }, cancellationToken: t), _logger, "MigrateSubscriptionProduct");
            return ToDto(result.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."));
        });

    private Task<SubscriptionDto> Change(string user, int id, CancellationToken ct, string what, Func<CancellationToken, Task<SubscriptionResponse>> call) =>
        Budget(ct, async t =>
        {
            await OwnedAsync(user, id, t);
            var result = await MaxioErrors.RunAsync(() => call(t), _logger, what);
            return ToDto(result.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."));
        });

    private static SubscriptionDto ToDto(Subscription s)
    {
        var balance = s.BalanceInCents;
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.ToString(),
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            Paid = balance == null ? throw new BillingException(502, "The billing system did not report a balance for the subscription.") : balance <= 0,
            BalanceInCents = balance,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
            OnHoldAt = s.OnHoldAt
        };
    }

    // ---------------------------------------------------------------- usage

    public Task<UsageDto> UsageAsync(string user, int id, string? date, CancellationToken ct) =>
        Budget(ct, async t =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                throw new BillingException(400, "date is required, as YYYY-MM-DD.");
            }
            await OwnedAsync(user, id, t);
            var comps = await MaxioErrors.RunAsync(() => _client.SubscriptionComponents.ListSubscriptionComponents(
                new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), _logger, "ListSubscriptionComponents");

            var dto = new UsageDto { Date = day.ToString("yyyy-MM-dd") };
            foreach (var c in comps.Select(x => x.Component).Where(x => x != null && x.ComponentId != null))
            {
                // only metered / prepaid components record usage
                if (c!.Kind != ComponentKind.MeteredComponent && c.Kind != ComponentKind.PrepaidUsageComponent) { continue; }
                var entry = new ComponentUsageDto { ComponentId = c.ComponentId!.Value, Handle = c.ComponentHandle, Name = c.Name, Unit = c.UnitName };
                // Window widened by a day each side: the site time zone is unknown here; filter on the returned local date below.
                var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                var complete = false;
                for (var page = 1; page <= MaxPages; page++)
                {
                    var batch = await MaxioErrors.RunAsync(() => _client.SubscriptionComponents.ListUsages(
                        new Req.SubscriptionComponents.ListUsagesRequest
                        {
                            SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                            ComponentId = ComponentIdModel.Int(c.ComponentId!.Value),
                            SinceDate = since,
                            UntilDate = until,
                            Page = page,
                            PerPage = PageSize
                        }, cancellationToken: t), _logger, "ListUsages");
                    foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                    {
                        if (u!.CreatedAt is { } created && DateOnly.FromDateTime(created.DateTime) == day)
                        {
                            entry.Usages.Add(new UsageEntryDto { Id = u.Id, Quantity = u.Quantity?.ToString(), Memo = u.Memo, CreatedAt = created });
                        }
                    }
                    if (batch.Count < PageSize) { complete = true; break; }
                }
                entry.Truncated = !complete;
                dto.Truncated |= entry.Truncated;
                dto.Components.Add(entry);
            }
            return dto;
        });

    // ---------------------------------------------------------------- staff

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct) =>
        Budget(ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(name)) { throw new BillingException(400, "name is required."); }
            if (monthlyPrice == null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            {
                throw new BillingException(400, "monthlyPrice is required: a non-negative amount with at most 2 decimals.");
            }
            if (string.IsNullOrWhiteSpace(brand)) { throw new BillingException(400, "brand is required."); }
            var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(t);
            var chosen = brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
            if (chosen == null) { throw new BillingException(400, $"'{brand}' is not a brand in the catalog."); }

            var familyHandle = FamilyPrefix + chosen.Id;
            await EnsureFamilyAsync(familyHandle, chosen.Brand, t);

            var handle = $"eshop-b{chosen.Id}-{Slug(name)}";
            var claim = await ClaimAsync($"plan:{chosen.Id}:{name.Trim().ToLowerInvariant()}", "a plan with this name is being created or already exists");
            try
            {
                ProductResponse created;
                try
                {
                    created = await MaxioErrors.RunAsync(() => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
                    {
                        ProductFamilyId = "handle:" + familyHandle,
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Description = $"{name.Trim()} ({chosen.Brand})",
                                PriceInCents = (long)(monthlyPrice.Value * 100m),
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                Handle = handle
                            }
                        }
                    }, cancellationToken: t), _logger, "CreateProduct");
                }
                catch (BillingException ex) when (MaxioErrors.IsUnknownOutcome(ex) || ex.StatusCode == 504)
                {
                    created = await MaxioErrors.RunAsync(() => _client.Products.ReadProductByHandle(
                        new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), _logger, "ReadProductByHandle");
                }
                var p = created.Product ?? throw new BillingException(502, "The billing system returned no product.");
                return ToPlan(p, brands.ToDictionary(b => b.Id, b => b.Brand));
            }
            finally
            {
                await ReleaseAsync(claim);
            }
        });

    private async Task EnsureFamilyAsync(string handle, string brandName, CancellationToken ct)
    {
        async Task<bool> ExistsAsync()
        {
            var families = await MaxioErrors.RunAsync(() => _client.ProductFamilies.ListProductFamilies(
                new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct), _logger, "ListProductFamilies");
            return families.Any(f => f.ProductFamily?.Handle == handle);
        }

        if (await ExistsAsync()) { return; }
        MaxioClaim claim;
        try
        {
            claim = await ClaimAsync($"family:{handle}", "brand family is being created");
        }
        catch (DuplicateException)
        {
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(500, ct);
                if (await ExistsAsync()) { return; }
            }
            throw;
        }
        try
        {
            try
            {
                await MaxioErrors.RunAsync(() => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
                }, cancellationToken: ct), _logger, "CreateProductFamily");
            }
            catch (BillingException ex) when (MaxioErrors.IsUnknownOutcome(ex) || ex.StatusCode == 504)
            {
                if (!await ExistsAsync()) { throw; }
            }
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    public Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) =>
        Budget(ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3) { throw new BillingException(400, "currency is required, as a 3-letter code."); }
            if (price == null || price < 0) { throw new BillingException(400, "price is required: a non-negative amount."); }
            currency = currency.Trim().ToUpperInvariant();

            var product = await MaxioErrors.RunAsync(() => _client.Products.ReadProduct(
                new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t), _logger, "ReadProduct");
            var pricePointId = product.Product?.DefaultProductPricePointId
                ?? throw new BillingException(422, "The plan has no default price point.");

            var claim = await ClaimAsync($"currency:{pricePointId}:{currency}", "this currency price is being created");
            try
            {
                var whole = (int)Math.Ceiling(price.Value);
                CurrencyPricesResponse created;
                try
                {
                    created = await MaxioErrors.RunAsync(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<CreateProductCurrencyPrice>
                                {
                                    new() { Currency = currency, Price = whole, Role = CurrencyPriceRole.Baseline }
                                }
                            }
                        }, cancellationToken: t), _logger, "CreateProductCurrencyPrices");
                }
                catch (BillingException ex) when (MaxioErrors.IsUnknownOutcome(ex) || ex.StatusCode == 504)
                {
                    var settled = await ReadCurrencyPricesAsync(planId, pricePointId, currency, t);
                    if (settled == null) { throw; }
                    created = settled;
                }
                var item = created.CurrencyPrices.FirstOrDefault(c => c.Currency == currency) ?? created.CurrencyPrices.FirstOrDefault();
                if (item?.Id != null && (decimal)whole != price.Value)
                {
                    created = await MaxioErrors.RunAsync(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = item.Id.Value, Price = (double)price.Value } }
                            }
                        }, cancellationToken: t), _logger, "UpdateProductCurrencyPrices");
                    item = created.CurrencyPrices.FirstOrDefault(c => c.Id == item.Id) ?? item;
                }
                return new CurrencyPriceDto { PlanId = planId, Currency = item?.Currency ?? currency, Price = item?.Price ?? (double)price.Value };
            }
            finally
            {
                await ReleaseAsync(claim);
            }
        });

    private async Task<CurrencyPricesResponse?> ReadCurrencyPricesAsync(int planId, int pricePointId, string currency, CancellationToken ct)
    {
        var read = await MaxioErrors.RunAsync(() => _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId),
            PricePointId = PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true
        }, cancellationToken: ct), _logger, "ReadProductPricePoint");
        var prices = read.PricePoint?.CurrencyPrices?.Where(c => c.Currency == currency).ToList();
        return prices is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = prices } : null;
    }

    public Task<NextBillingDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) =>
        Budget(ct, async t =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                throw new BillingException(400, "date is required, as YYYY-MM-DD.");
            }
            // noon UTC keeps the calendar day in every time zone near the site's
            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            var updated = await MaxioErrors.RunAsync(() => _client.Subscriptions.UpdateSubscription(
                new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, cancellationToken: t), _logger, "UpdateSubscription");
            var s = updated.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            return new NextBillingDto { SubscriptionId = s.Id ?? id, NextBillingDate = day.ToString("yyyy-MM-dd"), CurrentPeriodEndsAt = s.CurrentPeriodEndsAt };
        });

    // ------------------------------------------------------------- plumbing

    private async Task<T> Budget<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TotalBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    /// <summary>Writes a claim row before the Maxio call; the primary key refuses a second claimer.</summary>
    private async Task<MaxioClaim> ClaimAsync(string key, string conflictReason)
    {
        var claim = new MaxioClaim { Key = key, Reference = Guid.NewGuid().ToString("N") };
        _db.MaxioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new DuplicateException(conflictReason);
        }
        return claim;
    }

    private async Task ReleaseAsync(MaxioClaim claim)
    {
        try
        {
            _db.MaxioClaims.Remove(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release claim {Key}", claim.Key);
        }
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) { sb.Append(ch); }
            else if (sb.Length > 0 && sb[^1] != '-') { sb.Append('-'); }
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? Guid.NewGuid().ToString("N")[..8] : slug;
    }
}

public class PlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal MonthlyPrice { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? Brand { get; set; }
}

public class PlanListDto
{
    public List<PlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public bool Paid { get; set; }
    public long? BalanceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public DateTimeOffset? OnHoldAt { get; set; }
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public string? Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class ComponentUsageDto
{
    public int ComponentId { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Unit { get; set; }
    public List<UsageEntryDto> Usages { get; set; } = new();
    public bool Truncated { get; set; }
}

public class UsageDto
{
    public string Date { get; set; } = string.Empty;
    public List<ComponentUsageDto> Components { get; set; } = new();
    public bool Truncated { get; set; }
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public double Price { get; set; }
}

public class NextBillingDto
{
    public int SubscriptionId { get; set; }
    public string NextBillingDate { get; set; } = string.Empty;
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
}
