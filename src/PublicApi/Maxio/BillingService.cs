using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.Specification;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int PlanId, string Handle, string Name, int BrandId, string Brand, decimal MonthlyPrice, bool Subscribed);
public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string? State, long? BalanceInCents,
    bool Paid, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);
public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);
public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Entries);
public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);
public record AddedPlanDto(int PlanId, string Handle, string Name, int BrandId, decimal MonthlyPrice);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
public record NextBillingDateDto(int SubscriptionId, string NextBillingDate);

/// <summary>
/// Subscription billing on top of the Maxio SDK. Maxio is the system of record; the local tables only
/// record which Maxio objects belong to which shopper and hold the duplicate claims.
/// </summary>
public class BillingService
{
    private const string FamilyPrefix = "eshop-brand-";
    private static readonly Regex FamilyHandle = new("^eshop-brand-(\\d+)$", RegexOptions.Compiled);
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> users, IMemoryCache cache, ILogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _users = users;
        _cache = cache;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlansResponse> ListPlans(string buyer, CancellationToken ct) => Bounded(async token =>
    {
        var (plans, truncated) = await LoadOfferedPlans(token);
        var held = await _db.MaxioSubscriptionLinks.Where(l => l.BuyerId == buyer)
            .Select(l => l.PlanHandle).ToListAsync(token);
        var dtos = plans.Select(p => ToPlanDto(p.Product, p.BrandId, p.BrandName, held.Contains(p.Product.Handle!))).ToList();
        return new PlansResponse(dtos, truncated);
    }, ct);

    private record OfferedPlan(Product Product, int BrandId, string BrandName);

    private async Task<(List<OfferedPlan> Plans, bool Truncated)> LoadOfferedPlans(CancellationToken ct)
    {
        var brands = await _db.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, ct);
        var families = await Call<IReadOnlyList<ProductFamilyResponse>>(
            () => _client.ProductFamilies.ListProductFamilies(new(), cancellationToken: ct));
        var result = new List<OfferedPlan>();
        var truncated = false;
        foreach (var fam in families.Select(f => f.ProductFamily).Where(f => f is { Id: not null, Handle: not null, ArchivedAt: null }))
        {
            var m = FamilyHandle.Match(fam!.Handle!);
            if (!m.Success || !brands.TryGetValue(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), out var brandName))
                continue;
            var brandId = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var page = 1;
            while (true)
            {
                var pageNo = page;
                var products = await Call<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(
                    () => _client.ProductFamilies.ListProductsForProductFamily(new()
                    {
                        ProductFamilyId = fam.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Page = pageNo,
                        PerPage = 200,
                    }, cancellationToken: ct));
                foreach (var p in products.Select(x => x.Product))
                    if (p.ArchivedAt is null && p.Handle is not null)
                        result.Add(new OfferedPlan(p, brandId, brandName));
                if (products.Count < 200) break;
                if (++page > MaxPages) { truncated = true; break; }
            }
        }
        return (result, truncated);
    }

    private async Task<OfferedPlan> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new MaxioOperationException(400, "planHandle is required.");
        var (plans, truncated) = await LoadOfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => p.Product.Handle == handle);
        if (plan is null && truncated)
        {
            // The listing was cut short: confirm the handle directly before refusing it.
            var direct = await Call(() => _client.Products.ReadProductByHandle(new() { ApiHandle = handle }, cancellationToken: ct), allow404: true);
            plan = await AsOffered(direct?.Product, ct);
        }
        return plan ?? throw new MaxioOperationException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    private async Task<OfferedPlan?> AsOffered(Product? product, CancellationToken ct)
    {
        var handle = product?.ProductFamily?.Handle;
        if (product is null || product.ArchivedAt is not null || handle is null) return null;
        var m = FamilyHandle.Match(handle);
        if (!m.Success) return null;
        var brandId = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var brand = await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == brandId, ct);
        return brand is null ? null : new OfferedPlan(product, brandId, brand.Brand);
    }

    private static PlanDto ToPlanDto(Product p, int brandId, string brand, bool subscribed) =>
        new(p.Id ?? 0, p.Handle!, p.Name ?? p.Handle!, brandId, brand, (p.PriceInCents ?? 0) / 100m, subscribed);

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> Subscribe(string buyer, string? planHandle, CancellationToken ct) => Bounded(async token =>
    {
        var plan = await RequireOfferedPlan(planHandle, token);
        var customerId = await EnsureCustomer(buyer, token);

        // Claim (buyer, plan) BEFORE calling Maxio; the primary key refuses the second claim.
        var link = await _db.MaxioSubscriptionLinks.FirstOrDefaultAsync(l => l.BuyerId == buyer && l.PlanHandle == plan.Product.Handle, token);
        if (link is { MaxioSubscriptionId: not null })
            throw new MaxioOperationException(409, "You already hold a subscription to this plan.");
        if (link is null)
        {
            link = new MaxioSubscriptionLink
            {
                BuyerId = buyer,
                PlanHandle = plan.Product.Handle!,
                ClaimReference = Guid.NewGuid().ToString("N"),
                MaxioCustomerId = customerId,
            };
            _db.MaxioSubscriptionLinks.Add(link);
            try { await _db.SaveChangesAsync(token); }
            catch (DbUpdateException)
            {
                _db.Entry(link).State = EntityState.Detached;
                throw new MaxioOperationException(409, "You already hold a subscription to this plan, or a request for it is in progress.");
            }
        }
        else
        {
            // a claim left behind by an earlier unfinished attempt: reconcile by its reference
            var existing = await FindByReference(link.ClaimReference, token);
            if (existing?.Id is not null)
            {
                link.MaxioSubscriptionId = existing.Id;
                await _db.SaveChangesAsync(token);
                return await BuildDto(existing, token);
            }
        }

        Subscription created;
        try
        {
            var site = await IsRelationshipInvoicing(token);
            created = await Write<Subscription, CreateSubscriptionError>(
                async () => (await _client.Subscriptions.CreateSubscription(new()
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Product.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = site ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                            Reference = link.ClaimReference,
                        },
                    },
                }, cancellationToken: token)).Subscription!,
                () => FindByReference(link.ClaimReference, token));
        }
        catch (MaxioOperationException)
        {
            // Maxio refused (or nothing was applied): release the claim so the shopper can retry.
            // An unknown outcome (502) keeps it so a retry reconciles by reference instead of creating a twin.
            if (_lastFailureKeepsClaim) _lastFailureKeepsClaim = false;
            else { _db.MaxioSubscriptionLinks.Remove(link); await _db.SaveChangesAsync(CancellationToken.None); }
            throw;
        }

        link.MaxioSubscriptionId = created.Id;
        await _db.SaveChangesAsync(token);
        return await BuildDto(created, token);
    }, ct);

    private bool _lastFailureKeepsClaim;

    private async Task<int> EnsureCustomer(string buyer, CancellationToken ct)
    {
        var row = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(c => c.BuyerId == buyer, ct);
        if (row?.MaxioCustomerId is not null) return row.MaxioCustomerId.Value;
        if (row is null)
        {
            row = new MaxioCustomerLink { BuyerId = buyer };
            _db.MaxioCustomerLinks.Add(row);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                _db.Entry(row).State = EntityState.Detached;
                var other = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(c => c.BuyerId == buyer, ct);
                if (other?.MaxioCustomerId is not null) return other.MaxioCustomerId.Value;
                throw new MaxioOperationException(409, "Your billing profile is being set up; try again in a moment.");
            }
        }

        // reconcile: the customer may already exist in Maxio under this reference
        var found = await Call(() => _client.Customers.ReadCustomerByReference(new() { Reference = buyer }, cancellationToken: ct), allow404: true);
        var id = found?.Customer?.Id;
        if (id is null)
        {
            var user = await _users.FindByNameAsync(buyer);
            var email = user?.Email ?? (buyer.Contains('@') ? buyer : null);
            if (string.IsNullOrWhiteSpace(email))
            {
                _db.MaxioCustomerLinks.Remove(row);
                await _db.SaveChangesAsync(CancellationToken.None);
                throw new MaxioOperationException(422, "Your account has no e-mail address, which billing requires.");
            }
            try
            {
                var created = await Write<CustomerResponse, CreateCustomerError>(
                    () => _client.Customers.CreateCustomer(new()
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = email.Split('@')[0],
                                LastName = "Shopper",
                                Email = email,
                                Reference = buyer,
                            },
                        },
                    }, cancellationToken: ct),
                    async () => (await Call(() => _client.Customers.ReadCustomerByReference(new() { Reference = buyer }, cancellationToken: ct), allow404: true)));
                id = created.Customer.Id;
            }
            catch (MaxioOperationException)
            {
                if (_lastFailureKeepsClaim) _lastFailureKeepsClaim = false;
                else { _db.MaxioCustomerLinks.Remove(row); await _db.SaveChangesAsync(CancellationToken.None); }
                throw;
            }
        }
        if (id is null) throw new MaxioOperationException(502, "The billing system returned no customer id.");
        row.MaxioCustomerId = id;
        await _db.SaveChangesAsync(ct);
        return id.Value;
    }

    private async Task<Subscription?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.FindSubscription(new() { Reference = reference }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _) || ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is ApiException or SdkException)
        {
            throw Translate(ex);
        }
    }

    private async Task<bool> IsRelationshipInvoicing(CancellationToken ct)
    {
        if (_cache.TryGetValue("maxio-ri", out bool cached)) return cached;
        var site = await Call(() => _client.Sites.ReadSite(cancellationToken: ct));
        var ri = site.Site.RelationshipInvoicingEnabled == true;
        _cache.Set("maxio-ri", ri, TimeSpan.FromMinutes(10));
        return ri;
    }

    // ---------------------------------------------------------------- read / state changes

    private async Task<MaxioSubscriptionLink> RequireLink(string buyer, int subscriptionId, CancellationToken ct) =>
        await _db.MaxioSubscriptionLinks.FirstOrDefaultAsync(l => l.BuyerId == buyer && l.MaxioSubscriptionId == subscriptionId, ct)
        ?? throw new MaxioOperationException(404, "Subscription not found.");

    private async Task<Subscription> ReadOwned(MaxioSubscriptionLink link, CancellationToken ct)
    {
        var sub = (await Call(() => _client.Subscriptions.ReadSubscription(new() { SubscriptionId = link.MaxioSubscriptionId!.Value }, cancellationToken: ct),
            allow404: true))?.Subscription;
        if (sub is null || (link.MaxioCustomerId is not null && sub.Customer?.Id != link.MaxioCustomerId))
            throw new MaxioOperationException(404, "Subscription not found.");
        return sub;
    }

    public Task<SubscriptionDto> GetSubscription(string buyer, int subscriptionId, CancellationToken ct) => Bounded(async token =>
    {
        var link = await RequireLink(buyer, subscriptionId, token);
        return await BuildDto(await ReadOwned(link, token), token);
    }, ct);

    private async Task<SubscriptionDto> BuildDto(Subscription s, CancellationToken ct)
    {
        // paid = the shopper owes nothing. An unknown balance is never read as paid.
        var paid = s.BalanceInCents is long b && b <= 0;
        if (paid && s.Id is int id && await IsRelationshipInvoicing(ct))
            paid = !await HasOpenInvoice(id, ct);
        return new SubscriptionDto(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.State?.Value, s.BalanceInCents, paid, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    private async Task<bool> HasOpenInvoice(int subscriptionId, CancellationToken ct)
    {
        for (var page = 1; page <= 10; page++)
        {
            var pageNo = page;
            var res = await Call(() => _client.Invoices.ListInvoices(new() { SubscriptionId = subscriptionId, Status = InvoiceStatus.Open, Page = pageNo, PerPage = 200 }, cancellationToken: ct));
            if (res.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0))
                return true;
            if (res.Invoices.Count < 200) return false;
        }
        return true; // cap hit without an answer: never over-claim "paid"
    }

    private static bool Is(SubscriptionState? state, params SubscriptionState[] any) => state is not null && any.Any(a => state == a);

    public Task<SubscriptionDto> Pause(string buyer, int id, CancellationToken ct) => Bounded(async token =>
    {
        var link = await RequireLink(buyer, id, token);
        var sub = await ReadOwned(link, token);
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new MaxioOperationException(409, $"Only an active subscription can be paused (it is {sub.State?.Value}).");
        var after = await Write<Subscription, PauseSubscriptionError>(
            async () => (await _client.SubscriptionStatus.PauseSubscription(new() { SubscriptionId = id }, cancellationToken: token)).Subscription!,
            async () => Is((await ReadOwned(link, token)).State, SubscriptionState.OnHold) ? await ReadOwned(link, token) : null);
        return await BuildDto(after, token);
    }, ct);

    public Task<SubscriptionDto> Resume(string buyer, int id, CancellationToken ct) => Bounded(async token =>
    {
        var link = await RequireLink(buyer, id, token);
        var sub = await ReadOwned(link, token);
        if (!Is(sub.State, SubscriptionState.OnHold))
            throw new MaxioOperationException(409, $"Only a paused subscription can be resumed (it is {sub.State?.Value}).");
        var after = await Write<Subscription, ResumeSubscriptionError>(
            async () => (await _client.SubscriptionStatus.ResumeSubscription(new() { SubscriptionId = id }, cancellationToken: token)).Subscription!,
            async () => { var s = await ReadOwned(link, token); return Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing) ? s : null; });
        return await BuildDto(after, token);
    }, ct);

    public Task<SubscriptionDto> Cancel(string buyer, int id, CancellationToken ct) => Bounded(async token =>
    {
        var link = await RequireLink(buyer, id, token);
        var sub = await ReadOwned(link, token);
        if (Is(sub.State, SubscriptionState.Canceled))
            throw new MaxioOperationException(409, "The subscription is already cancelled.");
        var after = await Write<Subscription, CancelSubscriptionError>(
            async () => (await _client.SubscriptionStatus.CancelSubscription(new() { SubscriptionId = id }, cancellationToken: token)).Subscription!,
            async () => { var s = await ReadOwned(link, token); return Is(s.State, SubscriptionState.Canceled) ? s : null; });
        return await BuildDto(after, token);
    }, ct);

    public Task<SubscriptionDto> Restart(string buyer, int id, CancellationToken ct) => Bounded(async token =>
    {
        var link = await RequireLink(buyer, id, token);
        var sub = await ReadOwned(link, token);
        if (!Is(sub.State, SubscriptionState.Canceled))
            throw new MaxioOperationException(409, $"Only a cancelled subscription can be restarted (it is {sub.State?.Value}).");
        var after = await Write<Subscription, ReactivateSubscriptionError>(
            async () => (await _client.SubscriptionStatus.ReactivateSubscription(new()
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }, // restart must not forgive what is owed
            }, cancellationToken: token)).Subscription!,
            async () => { var s = await ReadOwned(link, token); return Is(s.State, SubscriptionState.Canceled) ? null : s; });
        return await BuildDto(after, token);
    }, ct);

    public Task<SubscriptionDto> Switch(string buyer, int id, string? planHandle, CancellationToken ct) => Bounded(async token =>
    {
        var link = await RequireLink(buyer, id, token);
        var plan = await RequireOfferedPlan(planHandle, token);
        var target = plan.Product.Handle!;
        var sub = await ReadOwned(link, token);
        if (sub.Product?.Handle == target)
            throw new MaxioOperationException(409, "The subscription is already on that plan.");

        var newLink = new MaxioSubscriptionLink
        {
            BuyerId = buyer,
            PlanHandle = target,
            ClaimReference = Guid.NewGuid().ToString("N"),
            MaxioCustomerId = link.MaxioCustomerId,
        };
        _db.MaxioSubscriptionLinks.Add(newLink);
        try { await _db.SaveChangesAsync(token); }
        catch (DbUpdateException)
        {
            _db.Entry(newLink).State = EntityState.Detached;
            throw new MaxioOperationException(409, "You already hold a subscription to that plan.");
        }

        Subscription after;
        try
        {
            Task<Subscription?> Landed() => ReadOwned(link, token).ContinueWith(t => t.Result.Product?.Handle == target ? t.Result : null, token);
            if (Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
            {
                after = await Write<Subscription, MigrateSubscriptionProductError>(
                    async () => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new()
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = target, PreservePeriod = true },
                        },
                    }, cancellationToken: token)).Subscription!, Landed);
            }
            else
            {
                // cancelled / paused / past-due: migration needs an active subscription, a product update does not
                after = await Write<Subscription, UpdateSubscriptionError>(
                    async () => (await _client.Subscriptions.UpdateSubscription(new()
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } },
                    }, cancellationToken: token)).Subscription!, Landed);
            }
            if (after.Product?.Handle != target)
            {
                var reread = await ReadOwned(link, token);
                if (reread.Product?.Handle != target)
                    throw new MaxioOperationException(502, "The billing system did not move the subscription to the new plan.");
                after = reread;
            }
        }
        catch (MaxioOperationException)
        {
            if (_lastFailureKeepsClaim) _lastFailureKeepsClaim = false;
            else { _db.MaxioSubscriptionLinks.Remove(newLink); await _db.SaveChangesAsync(CancellationToken.None); }
            throw;
        }

        newLink.MaxioSubscriptionId = id;
        _db.MaxioSubscriptionLinks.Remove(link);
        await _db.SaveChangesAsync(token);
        return await BuildDto(after, token);
    }, ct);

    // ---------------------------------------------------------------- usage

    public Task<UsageResponse> UsageForDay(string buyer, int id, string? date, CancellationToken ct) => Bounded(async token =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioOperationException(400, "date is required, formatted yyyy-MM-dd.");
        var link = await RequireLink(buyer, id, token);
        var sub = await ReadOwned(link, token);
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var end = start.AddDays(1);

        var comps = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(new() { SubscriptionId = id }, cancellationToken: token));
        var truncated = false;
        var output = new List<ComponentUsageDto>();
        foreach (var c in comps.Select(x => x.Component).Where(x => x?.ComponentId is not null && x.Kind == ComponentKind.MeteredComponent))
        {
            var entries = new List<UsageEntryDto>();
            var page = 1;
            while (true)
            {
                var pageNo = page;
                var usages = await Call(() => _client.SubscriptionComponents.ListUsages(new()
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    SinceDate = start,
                    UntilDate = end,
                    Page = pageNo,
                    PerPage = 200,
                }, cancellationToken: token));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u.CreatedAt is not { } at || at < start || at >= end) continue;
                    entries.Add(new UsageEntryDto(u.Id, at, QuantityOf(u.Quantity), u.Memo));
                }
                if (usages.Count < 200) break;
                if (++page > 100) { truncated = true; break; }
            }
            output.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), output, truncated);
    }, ct);

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff

    public Task<AddedPlanDto> AddPlan(string? name, decimal? monthlyPrice, int? brandId, CancellationToken ct) => Bounded(async token =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioOperationException(400, "name is required.");
        if (brandId is null) throw new MaxioOperationException(400, "catalogBrandId is required.");
        if (monthlyPrice is not { } price || price <= 0 || price * 100 != decimal.Truncate(price * 100))
            throw new MaxioOperationException(422, "monthlyPrice must be greater than zero, with at most two decimals.");
        var brand = await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == brandId, token)
            ?? throw new MaxioOperationException(422, $"Brand {brandId} is not in the catalog.");
        var slug = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0) throw new MaxioOperationException(422, "name must contain letters or digits.");
        var handle = $"eshop-{brand.Id}-{slug}";
        var cents = (long)(price * 100);

        var familyId = await EnsureFamily(brand, token);

        var claim = new MaxioPlanClaim { Handle = handle, CatalogBrandId = brand.Id };
        _db.MaxioPlanClaims.Add(claim);
        try { await _db.SaveChangesAsync(token); }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new MaxioOperationException(409, "A plan with that name already exists for this brand.");
        }
        try
        {
            var created = await Write<Product, CreateProductError>(
                async () => (await _client.Products.CreateProduct(new()
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = $"{brand.Brand} plan",
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, cancellationToken: token)).Product,
                async () => (await Call(() => _client.Products.ReadProductByHandle(new() { ApiHandle = handle }, cancellationToken: token), allow404: true))?.Product);
            return new AddedPlanDto(created.Id ?? 0, created.Handle ?? handle, created.Name ?? name, brand.Id, (created.PriceInCents ?? cents) / 100m);
        }
        catch (MaxioOperationException)
        {
            if (_lastFailureKeepsClaim) _lastFailureKeepsClaim = false;
            else { _db.MaxioPlanClaims.Remove(claim); await _db.SaveChangesAsync(CancellationToken.None); }
            throw;
        }
    }, ct);

    private async Task<int> EnsureFamily(CatalogBrand brand, CancellationToken ct)
    {
        var row = await _db.MaxioBrandFamilies.FirstOrDefaultAsync(f => f.CatalogBrandId == brand.Id, ct);
        if (row?.ProductFamilyId is not null) return row.ProductFamilyId.Value;
        if (row is null)
        {
            row = new MaxioBrandFamily { CatalogBrandId = brand.Id };
            _db.MaxioBrandFamilies.Add(row);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                _db.Entry(row).State = EntityState.Detached;
                var other = await _db.MaxioBrandFamilies.AsNoTracking().FirstOrDefaultAsync(f => f.CatalogBrandId == brand.Id, ct);
                if (other?.ProductFamilyId is not null) return other.ProductFamilyId.Value;
                throw new MaxioOperationException(409, "The brand is being set up in billing; try again in a moment.");
            }
        }
        var handle = FamilyPrefix + brand.Id.ToString(CultureInfo.InvariantCulture);
        async Task<int?> Lookup() =>
            (await Call<IReadOnlyList<ProductFamilyResponse>>(() => _client.ProductFamilies.ListProductFamilies(new(), cancellationToken: ct)))
            .Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;

        var id = await Lookup();
        if (id is null)
        {
            try
            {
                var created = await Write<ProductFamily, CreateProductFamilyError>(
                    async () => (await _client.ProductFamilies.CreateProductFamily(new()
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle, Description = $"Plans of the {brand.Brand} brand" },
                        },
                    }, cancellationToken: ct)).ProductFamily!,
                    async () => { var i = await Lookup(); return i is null ? null : new ProductFamily { Id = i }; });
                id = created.Id;
            }
            catch (MaxioOperationException)
            {
                if (_lastFailureKeepsClaim) _lastFailureKeepsClaim = false;
                else { _db.MaxioBrandFamilies.Remove(row); await _db.SaveChangesAsync(CancellationToken.None); }
                throw;
            }
        }
        if (id is null) throw new MaxioOperationException(502, "The billing system returned no product family id.");
        row.ProductFamilyId = id;
        await _db.SaveChangesAsync(ct);
        return id.Value;
    }

    public Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Bounded(async token =>
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new MaxioOperationException(400, "currency must be a three-letter ISO 4217 code.");
        if (price is not { } p || p <= 0 || p != decimal.Truncate(p) || p > int.MaxValue)
            throw new MaxioOperationException(422, "price must be a whole number greater than zero.");
        var code = currency.Trim().ToUpperInvariant();

        var product = (await Call(() => _client.Products.ReadProduct(new() { ProductId = planId }, cancellationToken: token), allow404: true))?.Product;
        var plan = await AsOffered(product, token) ?? throw new MaxioOperationException(404, "Plan not found.");
        var pricePointId = plan.Product.DefaultProductPricePointId
            ?? throw new MaxioOperationException(422, "The plan has no default price point to price.");

        var claim = new MaxioCurrencyPriceClaim { ProductId = planId, Currency = code };
        _db.MaxioCurrencyPriceClaims.Add(claim);
        try { await _db.SaveChangesAsync(token); }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new MaxioOperationException(409, "That currency already has a price on this plan.");
        }
        try
        {
            var created = await Write<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new()
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)p, Role = CurrencyPriceRole.Baseline }],
                    },
                }, cancellationToken: token),
                async () =>
                {
                    var pp = await _client.ProductPricePoints.ReadProductPricePoint(new()
                    {
                        ProductId = ProductIdOrHandle(planId),
                        PricePointId = PricePointIdOrHandle(pricePointId),
                        CurrencyPrices = true,
                    }, cancellationToken: token);
                    var cp = pp.PricePoint.CurrencyPrices?.FirstOrDefault(c => c.Currency == code);
                    return cp is null ? null : new CurrencyPricesResponse { CurrencyPrices = [cp] };
                });
            var got = created.CurrencyPrices.FirstOrDefault(c => c.Currency == code);
            return new CurrencyPriceDto(planId, code, got?.Price is double d ? (decimal)d : p);
        }
        catch (MaxioOperationException)
        {
            if (_lastFailureKeepsClaim) _lastFailureKeepsClaim = false;
            else { _db.MaxioCurrencyPriceClaims.Remove(claim); await _db.SaveChangesAsync(CancellationToken.None); }
            throw;
        }
    }, ct);

    private static ProductIdModel ProductIdOrHandle(int id) => ProductIdModel.Int(id);
    private static PricePointIdModel PricePointIdOrHandle(int id) => PricePointIdModel.Int(id);

    public Task<NextBillingDateDto> SetNextBillingDate(int id, string? date, CancellationToken ct) => Bounded(async token =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioOperationException(400, "date is required, formatted yyyy-MM-dd.");
        var link = await _db.MaxioSubscriptionLinks.AsNoTracking().FirstOrDefaultAsync(l => l.MaxioSubscriptionId == id, token)
            ?? throw new MaxioOperationException(404, "Subscription not found.");
        var sub = await ReadOwned(link, token);
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new MaxioOperationException(409, $"A {sub.State?.Value} subscription is not billed, so it has no next billing date.");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today)
            throw new MaxioOperationException(422, "The next billing date must be in the future.");
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        bool Matches(Subscription s) => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.ToOffset(offset).DateTime) == day;
        var after = await Write<Subscription, UpdateSubscriptionError>(
            async () => (await _client.Subscriptions.UpdateSubscription(new()
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: token)).Subscription!,
            async () => { var s = await ReadOwned(link, token); return Matches(s) ? s : null; });
        // the update response does not carry next_billing_at: confirm with a fresh read
        var confirmed = await ReadOwned(link, token);
        if (!Matches(confirmed))
            throw new MaxioOperationException(502, "The billing system did not apply the new next billing date.");
        return new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }, ct);

    // ---------------------------------------------------------------- SDK boundary

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try { return await work(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioOperationException(504, "The billing system took too long to answer.");
        }
    }

    /// <summary>A read through a Case B operation (no typed error body).</summary>
    private async Task<T> Call<T>(Func<Task<T>> op)
    {
        try { return await op(); }
        catch (Exception ex) when (ex is ApiException or SdkException) { throw Translate(ex); }
    }

    private async Task<T?> Call<T>(Func<Task<T>> op, bool allow404) where T : class
    {
        try { return await op(); }
        catch (ApiException<RawError> ex) when (allow404 && ex.StatusCode == HttpStatusCode.NotFound) { return null; }
        catch (Exception ex) when (ex is ApiException or SdkException) { throw Translate(ex); }
    }

    private async Task<T> Call<T, TError>(Func<Task<T>> op) where TError : ApiError => await Call(op);

    /// <summary>
    /// A write. When the connection fails the write may still have landed, so the outcome is settled by
    /// re-reading Maxio (<paramref name="landed"/> returns the result if the effect is there, else null).
    /// </summary>
    private async Task<T> Write<T, TError>(Func<Task<T>> send, Func<Task<T?>> landed) where T : class where TError : ApiError
    {
        try { return await send(); }
        catch (Exception ex) when (ex is SdkConnectionException)
        {
            _logger.LogWarning(ex, "Maxio write outcome unknown; reconciling");
            T? found;
            try { found = await landed(); }
            catch (Exception) { _lastFailureKeepsClaim = true; throw new MaxioOperationException(502, "The outcome of the request is unknown; retry to reconcile.", ex); }
            if (found is not null) return found;
            throw new MaxioOperationException(504, "The billing system did not answer and nothing was applied; it is safe to retry.", ex);
        }
        catch (ApiException<TError> ex) { throw Translate(ex, Describe(ex.Error)); }
        catch (Exception ex) when (ex is ApiException or SdkException) { throw Translate(ex); }
    }

    private static string? Describe(ApiError error)
    {
        static string? List(ErrorListResponse1? l) => l is null ? null : string.Join("; ", l.Errors);
        switch (error)
        {
            case CreateSubscriptionError e when e.TryGetErrorListResponse1(out var l): return List(l);
            case UpdateSubscriptionError e when e.TryGetErrorListResponse1(out var l): return List(l);
            case PauseSubscriptionError e when e.TryGetErrorListResponse1(out var l): return List(l);
            case ResumeSubscriptionError e when e.TryGetErrorListResponse1(out var l): return List(l);
            case ReactivateSubscriptionError e when e.TryGetErrorListResponse1(out var l): return List(l);
            case MigrateSubscriptionProductError e when e.TryGetErrorListResponse1(out var l): return List(l);
            case CreateProductError e when e.TryGetErrorListResponse1(out var l): return List(l);
            case CreateProductFamilyError e when e.TryGetErrorListResponse1(out var l): return List(l);
            case CreateProductCurrencyPricesError e when e.TryGetErrorArrayMapResponse1(out var m) && m.Errors is not null:
                return string.Join("; ", m.Errors.Select(kv => kv.Value.ValueKind == JsonValueKind.Array ? $"{kv.Key}: {string.Join(", ", kv.Value.EnumerateArray().Select(v => v.ToString()).Distinct())}" : $"{kv.Key}: {kv.Value}"));
        }
        return error.TryGetRawError(out var raw) ? Trim(raw.ReadAsString()) : null;
    }

    private static string Trim(string s) => s.Length <= 300 ? s : s[..300];

    /// <summary>One mapping from SDK failure kind to the application's 4xx/5xx answer.</summary>
    private MaxioOperationException Translate(Exception ex, string? reason = null)
    {
        switch (ex)
        {
            case MaxioOperationException m:
                return m;
            case ApiException api:
                var status = (int)api.StatusCode;
                if (reason is null && ex is ApiException<RawError> raw && status is 422)
                    reason = Trim(raw.Error.ReadAsString());
                _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}", status, api.Method, api.RequestUri?.AbsolutePath);
                if (ex is ResponseDeserializationException)
                    return new MaxioOperationException(502, "The billing system returned a response that could not be processed.", ex);
                return status switch
                {
                    404 => new MaxioOperationException(404, "Not found in the billing system.", ex),
                    422 => new MaxioOperationException(422, string.IsNullOrWhiteSpace(reason) ? "The billing system refused the request." : reason, ex),
                    401 or 403 => new MaxioOperationException(502, "The billing system rejected this application's credentials.", ex),
                    429 => new MaxioOperationException(503, "The billing system is temporarily busy; try again shortly.", ex),
                    _ => new MaxioOperationException(502, "The billing system could not process the request.", ex),
                };
            case SdkTimeoutException:
                return new MaxioOperationException(504, "The billing system took too long to answer.", ex);
            case SdkConnectionException:
                return new MaxioOperationException(502, "The billing system could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are not usable");
                return new MaxioOperationException(502, "The billing system credentials are not configured correctly.", ex);
            default:
                return new MaxioOperationException(502, "The billing system failed.", ex);
        }
    }
}
