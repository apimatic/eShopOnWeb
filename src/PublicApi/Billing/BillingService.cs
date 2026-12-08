using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Data.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Business rules of the subscription features. Maxio is the system of record; the app DB only holds links and claims.</summary>
public class BillingService
{
    private readonly MaxioGateway _maxio;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioGateway maxio, CatalogContext db, UserManager<ApplicationUser> users, IMemoryCache cache, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _db = db;
        _users = users;
        _cache = cache;
        _logger = logger;
    }

    public static string ShopperKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "Sign in to use subscriptions.");
        return name.Trim().ToLowerInvariant();
    }

    private static bool IsDefinite(BillingException ex) => ex.Status < 500;

    // ------------------------------------------------------------------ 1. plans

    public async Task<PlansResponse> ListPlans(CancellationToken ct)
    {
        var offered = await _maxio.GetOfferedPlans(ct);
        var handles = offered.Plans.Select(p => p.Handle).Where(h => h is not null).ToList();
        var brands = await (from pb in _db.PlanBrands.AsNoTracking()
                            join b in _db.CatalogBrands.AsNoTracking() on pb.CatalogBrandId equals b.Id
                            where handles.Contains(pb.Handle)
                            select new { pb.Handle, b.Brand }).ToListAsync(ct);
        var byHandle = brands.ToDictionary(x => x.Handle, x => x.Brand);
        var plans = offered.Plans.Select(p => ToPlan(p, p.Handle is not null && byHandle.TryGetValue(p.Handle, out var b) ? b : null)).ToList();
        return new PlansResponse(plans, offered.Truncated);
    }

    private static PlanDto ToPlan(Product p, string? brand) =>
        new(p.Id, p.Handle, p.Name, p.Description, p.PriceInCents, p.Interval, p.IntervalUnit?.ToString(), brand);

    private async Task<Product> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var offered = await _maxio.GetOfferedPlans(ct);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (offered.Truncated) throw new BillingException(502, "The plan catalog is too large to verify this plan.");
        throw new BillingException(409, $"'{handle.Trim()}' is not a plan you can subscribe to.");
    }

    // ------------------------------------------------------------------ 2. subscribe

    public async Task<SubscriptionDto> Subscribe(string shopperKey, string? handle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(handle, ct);
        var planHandle = plan.Handle!;
        var site = await GetSite(ct);
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var customerId = await EnsureCustomer(shopperKey, ct);

        // claim -> SDK call -> record the result
        var claim = new SubscriptionClaim
        {
            ShopperKey = shopperKey,
            PlanHandle = planHandle,
            Reference = "eshop-sub-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant()
        };
        _db.SubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.SubscriptionClaims.AsNoTracking().FirstAsync(c => c.ShopperKey == shopperKey && c.PlanHandle == planHandle, ct);
            if (existing.MaxioSubscriptionId is null)
            {
                var found = await _maxio.FindSubscriptionByReference(existing.Reference, ct);
                if (found?.Id is { } foundId)
                {
                    await _db.SubscriptionClaims.Where(c => c.ShopperKey == shopperKey && c.PlanHandle == planHandle)
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.MaxioSubscriptionId, foundId), ct);
                    return await ToDto(found, ct);
                }
                throw new BillingException(409, "A subscription to this plan is already being set up; try again shortly.");
            }
            throw new BillingException(409, "You already have a subscription to this plan. Restart or switch it instead.");
        }

        Subscription created;
        try
        {
            created = await _maxio.CreateSubscription(planHandle, customerId, method, claim.Reference, ct);
        }
        catch (BillingException ex) when (IsDefinite(ex))
        {
            await ReleaseClaim(shopperKey, planHandle);
            throw;
        }
        catch (BillingException ex)
        {
            // Unknown outcome: the write may have landed. Settle it by reference.
            var found = await TryFind(claim.Reference);
            if (found?.Id is null) throw new BillingException(502, "The outcome of the subscription request is unknown; try again shortly.", ex);
            created = found;
        }

        if (created.Id is { } subscriptionId)
            await _db.SubscriptionClaims.Where(c => c.ShopperKey == shopperKey && c.PlanHandle == planHandle)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.MaxioSubscriptionId, subscriptionId), ct);
        return await ToDto(created, ct);
    }

    private async Task ReleaseClaim(string shopperKey, string planHandle) =>
        await _db.SubscriptionClaims.Where(c => c.ShopperKey == shopperKey && c.PlanHandle == planHandle).ExecuteDeleteAsync();

    private async Task<Subscription?> TryFind(string reference)
    {
        try { return await _maxio.FindSubscriptionByReference(reference, CancellationToken.None); }
        catch (BillingException) { return null; }
    }

    private async Task<int> EnsureCustomer(string shopperKey, CancellationToken ct)
    {
        var link = await _db.MaxioShopperLinks.AsNoTracking().FirstOrDefaultAsync(l => l.ShopperKey == shopperKey, ct);
        if (link?.MaxioCustomerId is { } known) return known;

        if (link is null)
        {
            var claim = new MaxioShopperLink { ShopperKey = shopperKey };
            _db.MaxioShopperLinks.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                link = await _db.MaxioShopperLinks.AsNoTracking().FirstAsync(l => l.ShopperKey == shopperKey, ct);
                if (link.MaxioCustomerId is { } other) return other;
                // another request holds the claim: fall through and settle by reference
            }
        }

        int id;
        var existing = await _maxio.FindCustomerByReference(shopperKey, ct);
        if (existing?.Id is { } existingId)
        {
            id = existingId;
        }
        else
        {
            var (first, last, email) = await Identify(shopperKey);
            try
            {
                id = await _maxio.CreateCustomer(first, last, email, shopperKey, ct);
            }
            catch (BillingException ex) when (IsDefinite(ex))
            {
                await _db.MaxioShopperLinks.Where(l => l.ShopperKey == shopperKey && l.MaxioCustomerId == null).ExecuteDeleteAsync();
                throw;
            }
            catch (BillingException ex)
            {
                var found = await TryFindCustomer(shopperKey);
                if (found is null) throw new BillingException(502, "The outcome of the customer setup is unknown; try again shortly.", ex);
                id = found.Value;
            }
        }
        await _db.MaxioShopperLinks.Where(l => l.ShopperKey == shopperKey).ExecuteUpdateAsync(s => s.SetProperty(l => l.MaxioCustomerId, id), ct);
        return id;
    }

    private async Task<int?> TryFindCustomer(string reference)
    {
        try { return (await _maxio.FindCustomerByReference(reference, CancellationToken.None))?.Id; }
        catch (BillingException) { return null; }
    }

    private async Task<(string First, string Last, string Email)> Identify(string shopperKey)
    {
        var user = await _users.FindByNameAsync(shopperKey);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email) && shopperKey.Contains('@')) email = shopperKey;
        if (string.IsNullOrWhiteSpace(email)) throw new BillingException(409, "Your account has no email address, which billing requires.");
        var local = email.Split('@')[0];
        return (string.IsNullOrWhiteSpace(local) ? "Shopper" : local, "eShopOnWeb", email);
    }

    // ------------------------------------------------------------------ ownership + reads

    private async Task<Site> GetSite(CancellationToken ct)
    {
        if (_cache.TryGetValue("maxio-site", out Site? site) && site is not null) return site;
        site = await _maxio.ReadSite(ct);
        _cache.Set("maxio-site", site, TimeSpan.FromMinutes(5));
        return site;
    }

    private async Task<Subscription> LoadOwned(string shopperKey, int subscriptionId, CancellationToken ct)
    {
        var notFound = new BillingException(404, "Subscription not found.");
        var link = await _db.MaxioShopperLinks.AsNoTracking().FirstOrDefaultAsync(l => l.ShopperKey == shopperKey, ct);
        if (link?.MaxioCustomerId is not { } customerId) throw notFound;
        Subscription sub;
        try
        {
            sub = await _maxio.ReadSubscription(subscriptionId, ct);
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            throw notFound;
        }
        if (sub.Customer?.Id != customerId || !string.Equals(sub.Customer?.Reference, shopperKey, StringComparison.Ordinal)) throw notFound;
        return sub;
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is not { } balance) throw new BillingException(502, "The billing system did not report a balance.");
        var site = await GetSite(ct);
        var paid = balance == 0 && s.State != SubscriptionState.PastDue && s.State != SubscriptionState.Unpaid && s.State != SubscriptionState.SoftFailure;
        if (paid && site.RelationshipInvoicingEnabled == true && s.Id is { } id)
            paid = !await _maxio.HasOpenInvoiceDue(id, ct);
        return new SubscriptionDto(s.Id, s.State?.ToString(), paid, balance, s.Product?.Handle, s.Product?.Name, s.Product?.Id, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    public async Task<SubscriptionDto> GetSubscription(string shopperKey, int id, CancellationToken ct) =>
        await ToDto(await LoadOwned(shopperKey, id, ct), ct);

    // ------------------------------------------------------------------ 4-6. status changes

    private static BillingException Conflict(string reason) => new(409, reason);

    /// <summary>Runs a state change; when its outcome is unknown re-reads the subscription and accepts the settled target.</summary>
    private async Task<Subscription> Settle(int id, Func<Task<Subscription>> write, Func<Subscription, bool> reached, CancellationToken ct)
    {
        try
        {
            return await write();
        }
        catch (BillingException ex) when (!IsDefinite(ex))
        {
            try
            {
                var now = await _maxio.ReadSubscription(id, CancellationToken.None);
                if (reached(now)) return now;
            }
            catch (BillingException) { /* fall through */ }
            throw new BillingException(502, "The outcome of the change is unknown; check the subscription and try again.", ex);
        }
    }

    public async Task<SubscriptionDto> Pause(string shopperKey, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(shopperKey, id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw Conflict($"A subscription that is {sub.State} cannot be paused; only active or trialing ones can.");
        var next = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt;
        if (next is { } n && n - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw Conflict("A subscription cannot be paused within 24 hours of its next billing.");
        var paused = await Settle(id, () => _maxio.Pause(id, ct), s => s.State == SubscriptionState.OnHold, ct);
        return await ToDto(paused, ct);
    }

    public async Task<SubscriptionDto> Resume(string shopperKey, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(shopperKey, id, ct);
        if (sub.State != SubscriptionState.OnHold) throw Conflict($"Only a paused subscription can be resumed; this one is {sub.State}.");
        var resumed = await Settle(id, () => _maxio.Resume(id, ct), s => s.State != SubscriptionState.OnHold, ct);
        return await ToDto(resumed, ct);
    }

    public async Task<SubscriptionDto> Cancel(string shopperKey, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(shopperKey, id, ct);
        if (sub.State == SubscriptionState.Canceled) throw Conflict("This subscription is already cancelled.");
        var cancelled = await Settle(id, () => _maxio.Cancel(id, ct), s => s.State == SubscriptionState.Canceled, ct);
        return await ToDto(cancelled, ct);
    }

    public async Task<SubscriptionDto> Restart(string shopperKey, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(shopperKey, id, ct);
        if (sub.State != SubscriptionState.Canceled) throw Conflict($"Only a cancelled subscription can be restarted; this one is {sub.State}.");
        if (sub.CancellationMethod == CancellationMethod.Dunning)
            throw Conflict("This subscription was cancelled by the billing system for non-payment and cannot be restarted here.");
        var restarted = await Settle(id, () => _maxio.Reactivate(id, ct), s => s.State != SubscriptionState.Canceled, ct);
        return await ToDto(restarted, ct);
    }

    public async Task<SubscriptionDto> Switch(string shopperKey, int id, string? handle, CancellationToken ct)
    {
        var sub = await LoadOwned(shopperKey, id, ct);
        var plan = await RequireOfferedPlan(handle, ct);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw Conflict("The subscription is already on that plan.");
        var switched = await Settle(id, () => _maxio.SwitchPlan(id, plan.Handle!, ct), s => s.Product?.Handle == plan.Handle, ct);
        if (switched.Product?.Handle != plan.Handle)
            throw new BillingException(502, "The billing system did not move the subscription to the new plan.");
        return await ToDto(switched, ct);
    }

    // ------------------------------------------------------------------ 7. usage for a day

    public async Task<UsageResponse> GetUsage(string shopperKey, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must look like 2026-01-31.");
        await LoadOwned(shopperKey, id, ct);

        var components = await _maxio.ListMeteredComponents(id, ct);
        var result = new List<ComponentUsageDto>();
        var truncated = false;
        foreach (var component in components) // sequential: Maxio limits concurrent calls per site
        {
            if (component.ComponentId is not { } componentId) continue;
            var (usages, cut) = await _maxio.ListUsages(id, componentId, day, day.AddDays(1), ct);
            truncated |= cut;
            var entries = usages
                .Where(u => u.CreatedAt is { } c && DateOnly.FromDateTime(c.DateTime) == day) // local date in the offset Maxio reports
                .Select(u => new UsageEntryDto(u.Id, ToDecimal(u), u.Memo, u.CreatedAt))
                .ToList();
            result.Add(new ComponentUsageDto(componentId, component.Name, component.UnitName, entries.Sum(e => e.Quantity ?? 0m), entries));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal? ToDecimal(Usage u)
    {
        if (u.Quantity is not { } q) return null;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    // ------------------------------------------------------------------ 8. new plans

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) && ch < 128 ? ch : '-');
        var slug = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
        return slug.Length == 0 ? "plan" : slug;
    }

    public async Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is not { } price || price <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        if (decimal.Round(price, 2) != price) throw new BillingException(400, "monthlyPrice can have at most two decimals.");

        // brand must be one of the shop's catalog brands
        Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand? brand = null;
        if (request.BrandId is { } brandId)
            brand = await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == brandId, ct);
        else if (!string.IsNullOrWhiteSpace(request.Brand))
        {
            var wanted = request.Brand.Trim().ToLower();
            brand = (await _db.CatalogBrands.AsNoTracking().ToListAsync(ct)).FirstOrDefault(b => b.Brand.ToLower() == wanted);
        }
        else throw new BillingException(400, "brandId (or brand) is required.");
        if (brand is null) throw new BillingException(400, "That brand is not in the shop's catalog.");

        var families = await _maxio.ListProductFamilies(ct);
        if (families.Count != 1 || families[0].Id is null)
            throw new BillingException(409, "Plans can only be created when the billing site has exactly one product family.");

        var handle = Slug(name);
        var key = name.ToLowerInvariant();
        var claim = new PlanBrand { PlanKey = key, CatalogBrandId = brand.Id, Handle = handle };
        _db.PlanBrands.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "A plan with this name already exists.");
        }

        Product product;
        try
        {
            if (await _maxio.FindProductByHandle(handle, ct) is not null)
                throw new BillingException(409, "A plan with this name already exists in the billing system.");
            product = await _maxio.CreateProduct(families[0].Id!.Value.ToString(CultureInfo.InvariantCulture), name,
                string.IsNullOrWhiteSpace(request.Description) ? name : request.Description.Trim(),
                (long)(price * 100m), handle, ct);
        }
        catch (BillingException ex) when (IsDefinite(ex))
        {
            await _db.PlanBrands.Where(p => p.PlanKey == key && p.MaxioProductId == null).ExecuteDeleteAsync();
            throw;
        }
        catch (BillingException ex)
        {
            Product? found = null;
            try { found = await _maxio.FindProductByHandle(handle, CancellationToken.None); } catch (BillingException) { }
            if (found is null) throw new BillingException(502, "The outcome of the plan creation is unknown; check the plan list before retrying.", ex);
            product = found;
        }
        if (product.Id is { } productId)
            await _db.PlanBrands.Where(p => p.PlanKey == key).ExecuteUpdateAsync(s => s.SetProperty(p => p.MaxioProductId, productId), ct);
        return ToPlan(product, brand.Brand);
    }

    // ------------------------------------------------------------------ 9. currency price

    public async Task<CurrencyPriceResponse> SetCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (currency is null || currency.Length != 3 || !currency.All(char.IsAsciiLetter)) throw new BillingException(400, "currency must be a three-letter code.");
        if (request.Price is not { } price || price <= 0) throw new BillingException(400, "price must be greater than zero.");

        var offered = await _maxio.GetOfferedPlans(ct);
        var plan = offered.Plans.FirstOrDefault(p => p.Id == planId);
        if (plan is null)
            throw offered.Truncated ? new BillingException(502, "The plan catalog is too large to verify this plan.") : new BillingException(404, "Plan not found.");
        if (plan.DefaultProductPricePointId is not { } pricePointId)
            throw new BillingException(409, "This plan has no default price point to add a currency price to.");

        var site = await _maxio.ReadSite(ct);
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the site's own currency; pick another one.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is not enabled for this billing site.");

        var point = await _maxio.ReadPricePoint(planId, pricePointId, ct);
        var existing = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        IReadOnlyList<CurrencyPrice> result;
        try
        {
            if (existing?.Id is { } existingId)
                result = await _maxio.UpdateCurrencyPrice(pricePointId, existingId, (double)price, ct);
            else
            {
                if (decimal.Truncate(price) != price) throw new BillingException(400, "A new currency price must be a whole number of currency units.");
                result = await _maxio.CreateCurrencyPrice(pricePointId, currency, (int)price, ct);
            }
        }
        catch (BillingException ex) when (!IsDefinite(ex))
        {
            var again = await _maxio.ReadPricePoint(planId, pricePointId, CancellationToken.None);
            result = again.CurrencyPrices?.Where(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList() ?? new List<CurrencyPrice>();
            if (!result.Any(c => c.Price is { } p && Math.Abs(p - (double)price) < 0.0001))
                throw new BillingException(502, "The outcome of the currency price change is unknown; check the plan and try again.", ex);
        }
        var set = result.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        return new CurrencyPriceResponse(planId, currency, set?.Price ?? (double)price);
    }

    // ------------------------------------------------------------------ 10. next billing date

    public async Task<NextBillingDateResponse> SetNextBillingDate(int id, DateOnly? date, CancellationToken ct)
    {
        if (date is not { } day) throw new BillingException(400, "date is required (yyyy-MM-dd).");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1))) throw new BillingException(400, "date must be at least two days in the future.");

        var sub = await _maxio.ReadSubscription(id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw Conflict($"A {sub.State} subscription is not billed; only active or trialing ones are.");
        if (sub.SnapDay is not null) throw Conflict("This subscription bills on a calendar day, so its date cannot be moved to an arbitrary day.");
        var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt)?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (sub.CancelAtEndOfPeriod == true && sub.CurrentPeriodEndsAt is { } end && end <= at)
            throw Conflict("The subscription is set to end before that date, so it will not be billed then.");
        if (sub.DelayedCancelAt is { } dc && dc <= at || sub.ScheduledCancellationAt is { } sc && sc <= at || sub.ExpiresAt is { } ex && ex <= at)
            throw Conflict("The subscription ends before that date, so it will not be billed then.");

        var updated = await Settle(id, () => _maxio.SetNextBilling(id, at, ct), s => Matches(s, day), ct);
        if (!Matches(updated, day))
        {
            updated = await _maxio.ReadSubscription(id, ct);
            if (!Matches(updated, day)) throw new BillingException(502, "The billing system did not apply the new billing date.");
        }
        return new NextBillingDateResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static bool Matches(Subscription s, DateOnly day) =>
        s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == day;
}
