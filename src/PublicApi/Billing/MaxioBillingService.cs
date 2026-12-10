using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int BrandId, string Brand);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string State, string PlanHandle, string? PlanName, bool Paid,
    long? BalanceInCents, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt, string? Currency);
public record UsageRecordDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt);
public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity, IReadOnlyList<UsageRecordDto> Usages);
public record UsageDayDto(string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

/// <summary>Maxio is the billing system of record; this service is the only place the SDK is called.</summary>
public class MaxioBillingService
{
    private const string FamilyPrefix = "eshop-brand-";
    private const string CustomerPrefix = "eshop:";
    private const int PerPage = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<PlanListDto> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Bounded(ct);
        return await LoadOfferedPlansAsync(cts.Token);
    }

    private async Task<PlanListDto> LoadOfferedPlansAsync(CancellationToken ct)
    {
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        var families = await Call<IReadOnlyList<ProductFamilyResponse>, RawError>(() =>
            _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));

        var plans = new List<PlanDto>();
        var truncated = false;
        foreach (var f in families.Select(r => r.ProductFamily).Where(f => f?.Id != null && f.ArchivedAt == null))
        {
            var brand = brands.FirstOrDefault(b => FamilyPrefix + b.Id == f!.Handle);
            if (brand == null) continue;

            for (var page = 1; ; page++)
            {
                var pageNo = page;
                var batch = await Call<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(() =>
                    _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = f!.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Page = pageNo,
                        PerPage = PerPage
                    }, cancellationToken: ct));
                foreach (var p in batch.Select(b => b.Product))
                {
                    if (p == null || p.ArchivedAt != null || p.Id == null || string.IsNullOrEmpty(p.Handle)) continue;
                    if (p.Interval != 1 || p.IntervalUnit != IntervalUnit.Month) continue;
                    if (p.RequireCreditCard == true) continue; // card-less subscribe only
                    plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, (p.PriceInCents ?? 0) / 100m,
                        brand.Id, brand.Brand));
                }
                if (batch.Count < PerPage) break;
                if (page >= 20) { truncated = true; break; }
            }
        }
        return new PlanListDto(plans, truncated);
    }

    private async Task<PlanDto> RequireOfferedPlanByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var set = await LoadOfferedPlansAsync(ct);
        var plan = set.Plans.FirstOrDefault(p => p.Handle == handle);
        if (plan != null) return plan;
        if (set.Truncated)
            throw new BillingException(503, "The plan list is too large to check right now; try again later.");
        throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ------------------------------------------------------------ subscriptions

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        var customerRef = CustomerReference(user);
        var plan = await RequireOfferedPlanByHandleAsync(planHandle, ct);
        await EnsureCustomerAsync(user, customerRef, ct);

        var site = await Call<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: ct));
        var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        // claim -> SDK call -> record the result
        var claim = new SubscriptionClaim { CustomerReference = customerRef, PlanHandle = plan.Handle };
        await TakeClaimAsync(claim, "You already hold a subscription to this plan.", ct);

        SubscriptionResponse created;
        try
        {
            created = await Call<SubscriptionResponse, CreateSubscriptionError>(() =>
                _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerReference = customerRef,
                            PaymentCollectionMethod = method,
                            Reference = claim.ClaimId.ToString()
                        }
                    }
                }, cancellationToken: ct));
        }
        catch (BillingException ex) when (ex.Ambiguous)
        {
            // Outcome unknown: settle it by looking the subscription up by the reference we sent.
            created = await SettleCreateAsync(claim, ex);
        }
        catch
        {
            await ReleaseClaimAsync(claim);
            throw;
        }

        var sub = created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        claim.MaxioSubscriptionId = sub.Id;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Subscribed {Customer} to {Plan} as subscription {Id} ({State})", customerRef, plan.Handle, sub.Id, sub.State);
        return await ToDtoAsync(sub, ct);
    }

    private async Task<SubscriptionResponse> SettleCreateAsync(SubscriptionClaim claim, BillingException original)
    {
        try
        {
            return await Call<SubscriptionResponse, FindSubscriptionError>(() =>
                _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = claim.ClaimId.ToString() },
                    cancellationToken: CancellationToken.None));
        }
        catch (BillingException find) when (find.StatusCode == 404)
        {
            await ReleaseClaimAsync(claim); // Maxio does not hold it: the write did not land
            throw new BillingException(502, "Maxio did not answer; the subscription was not created. Try again.", false, original);
        }
        // any other failure: outcome stays unknown and the claim stays so a duplicate cannot slip in
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var sub = await LoadOwnedAsync(user, id, cts.Token);
        return await ToDtoAsync(sub, cts.Token);
    }

    public async Task<SubscriptionDto> PauseAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        var sub = await LoadOwnedAsync(user, id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription that is {StateName(sub)} cannot be paused; only active or trialing ones can.");
        await WriteStatusAsync(id, ct, () =>
            Call<SubscriptionResponse, PauseSubscriptionError>(() =>
                _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)),
            s => s == SubscriptionState.OnHold);
        return await ToDtoAsync(await ReadSubscriptionAsync(id, ct), ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        var sub = await LoadOwnedAsync(user, id, ct);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"A subscription that is {StateName(sub)} cannot be resumed; only paused (on hold) ones can.");
        await WriteStatusAsync(id, ct, () =>
            Call<SubscriptionResponse, ResumeSubscriptionError>(() =>
                _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)),
            s => s != SubscriptionState.OnHold);
        return await ToDtoAsync(await ReadSubscriptionAsync(id, ct), ct);
    }

    public async Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        var sub = await LoadOwnedAsync(user, id, ct);
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
            throw new BillingException(409, $"The subscription is already {StateName(sub)}.");
        await WriteStatusAsync(id, ct, () =>
            Call<SubscriptionResponse, CancelSubscriptionError>(() =>
                _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)),
            s => s == SubscriptionState.Canceled);

        // release the plan claim so the shopper may subscribe to this plan again
        var customerRef = CustomerReference(user);
        var claim = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.CustomerReference == customerRef && c.MaxioSubscriptionId == id, CancellationToken.None);
        if (claim != null)
        {
            _db.SubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        return await ToDtoAsync(await ReadSubscriptionAsync(id, ct), ct);
    }

    public async Task<SubscriptionDto> RestartAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        var sub = await LoadOwnedAsync(user, id, ct);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, $"A subscription that is {StateName(sub)} cannot be restarted; only canceled ones can.");

        var handle = sub.Product?.Handle ?? throw new BillingException(502, "Maxio returned no plan for the subscription.");
        var claim = new SubscriptionClaim { CustomerReference = CustomerReference(user), PlanHandle = handle, MaxioSubscriptionId = id };
        await TakeClaimAsync(claim, "You already hold a live subscription to this plan.", ct);
        try
        {
            await WriteStatusAsync(id, ct, () =>
                Call<SubscriptionResponse, ReactivateSubscriptionError>(() =>
                    _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new ReactivateSubscriptionRequest
                        {
                            Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true),
                            PreserveBalance = true // debt owed at cancellation is not forgiven
                        }
                    }, cancellationToken: ct)),
                s => s != SubscriptionState.Canceled);
            return await ToDtoAsync(await ReadSubscriptionAsync(id, ct), ct);
        }
        catch
        {
            await ReleaseClaimAsync(claim);
            throw;
        }
    }

    /// <summary>Runs a status write; if its outcome is unknown, settles it by re-reading the subscription.</summary>
    private async Task WriteStatusAsync(int id, CancellationToken ct, Func<Task<SubscriptionResponse>> write, Func<SubscriptionState?, bool> landed)
    {
        try
        {
            var res = await write();
            if (res.Subscription?.State != null && !landed(res.Subscription.State))
                _logger.LogWarning("Subscription {Id} is {State} after the write", id, res.Subscription.State);
        }
        catch (BillingException ex) when (ex.Ambiguous)
        {
            var again = await ReadSubscriptionAsync(id, CancellationToken.None);
            if (!landed(again.State)) throw;
        }
    }

    public async Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int id, string? planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        var sub = await LoadOwnedAsync(user, id, ct);
        var plan = await RequireOfferedPlanByHandleAsync(planHandle, ct);
        var oldHandle = sub.Product?.Handle;
        if (oldHandle == plan.Handle)
            throw new BillingException(422, "The subscription is already on that plan.");

        var customerRef = CustomerReference(user);
        var canceled = sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired;
        SubscriptionClaim? oldClaim = null;
        SubscriptionClaim? newClaim = null;
        if (!canceled)
        {
            // move the plan claim atomically: the new (customer, plan) key refuses a duplicate
            oldClaim = await _db.SubscriptionClaims.AsNoTracking().FirstOrDefaultAsync(c => c.CustomerReference == customerRef && c.MaxioSubscriptionId == id, ct);
            newClaim = new SubscriptionClaim { CustomerReference = customerRef, PlanHandle = plan.Handle, MaxioSubscriptionId = id };
            if (oldClaim != null) _db.SubscriptionClaims.Remove(await _db.SubscriptionClaims.FindAsync(new object[] { oldClaim.CustomerReference, oldClaim.PlanHandle }, ct) ?? oldClaim);
            await TakeClaimAsync(newClaim, "You already hold a subscription to that plan.", ct);
        }

        try
        {
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                await Call<SubscriptionResponse, MigrateSubscriptionProductError>(() =>
                    _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, cancellationToken: ct));
            }
            else
            {
                // canceled and other states: change the product in place, the state is left as it was
                await Call<SubscriptionResponse, UpdateSubscriptionError>(() =>
                    _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false }
                        }
                    }, cancellationToken: ct));
            }
        }
        catch (BillingException ex)
        {
            if (!ex.Ambiguous)
            {
                await RestoreSwitchClaimsAsync(oldClaim, newClaim);
                throw;
            }
            // unknown outcome: settle by re-reading the subscription
            var again = await ReadSubscriptionAsync(id, CancellationToken.None);
            if (again.Product?.Handle != plan.Handle)
            {
                await RestoreSwitchClaimsAsync(oldClaim, newClaim);
                throw;
            }
        }

        var after = await ReadSubscriptionAsync(id, ct);
        if (after.Product?.Handle != plan.Handle)
        {
            await RestoreSwitchClaimsAsync(oldClaim, newClaim);
            throw new BillingException(502, "Maxio did not move the subscription to the new plan.");
        }
        return await ToDtoAsync(after, ct);
    }

    private async Task RestoreSwitchClaimsAsync(SubscriptionClaim? oldClaim, SubscriptionClaim? newClaim)
    {
        if (newClaim == null) return;
        _db.ChangeTracker.Clear();
        var existing = await _db.SubscriptionClaims.FindAsync(newClaim.CustomerReference, newClaim.PlanHandle);
        if (existing != null) _db.SubscriptionClaims.Remove(existing);
        if (oldClaim != null)
            _db.SubscriptionClaims.Add(new SubscriptionClaim
            {
                CustomerReference = oldClaim.CustomerReference,
                PlanHandle = oldClaim.PlanHandle,
                ClaimId = oldClaim.ClaimId,
                MaxioSubscriptionId = oldClaim.MaxioSubscriptionId
            });
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    public async Task<UsageDayDto> GetUsageAsync(ClaimsPrincipal user, int id, DateOnly day, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        await LoadOwnedAsync(user, id, ct);

        var comps = await Call<IReadOnlyList<SubscriptionComponentResponse>, RawError>(() =>
            _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        // usage rows carry the site's UTC offset, so widen the window and keep rows whose own local date is the day
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var target = day.ToDateTime(TimeOnly.MinValue);

        var truncated = false;
        var result = new List<ComponentUsageDto>();
        foreach (var c in comps.Select(r => r.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var rows = new List<UsageRecordDto>();
            for (var page = 1; ; page++)
            {
                var pageNo = page;
                var batch = await Call<IReadOnlyList<UsageResponse>, RawError>(() =>
                    _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = pageNo,
                        PerPage = PerPage
                    }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt == null || u.CreatedAt.Value.Date != target) continue;
                    rows.Add(new UsageRecordDto(u.Id, QuantityOf(u.Quantity), u.Memo, u.CreatedAt));
                }
                if (batch.Count < PerPage) break;
                if (page >= 25) { truncated = true; break; }
            }
            result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, rows.Sum(r => r.Quantity), rows));
        }
        return new UsageDayDto(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0m;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0m;
    }

    // -------------------------------------------------------------------- staff

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brandName, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (monthlyPrice == null || monthlyPrice < 0) throw new BillingException(400, "A monthly price of zero or more is required.");
        if (decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value) throw new BillingException(400, "The monthly price can have at most two decimals.");
        if (string.IsNullOrWhiteSpace(brandName)) throw new BillingException(400, "A brand is required.");

        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, brandName.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? (int.TryParse(brandName, out var bid) ? brands.FirstOrDefault(b => b.Id == bid) : null);
        if (brand == null)
            throw new BillingException(422, $"'{brandName}' is not a brand in the catalog.");

        var familyId = await EnsureFamilyAsync(brand, ct);
        var handle = $"{brand.Id}-{Slug(name)}";
        var res = await Call<ProductResponse, CreateProductError>(() =>
            _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Description = name.Trim(),
                        Handle = handle,
                        PriceInCents = (long)(monthlyPrice.Value * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false
                    }
                }
            }, cancellationToken: ct));
        var p = res.Product;
        return new PlanDto(p.Id ?? 0, p.Handle ?? handle, p.Name ?? name, (p.PriceInCents ?? 0) / 100m, brand.Id, brand.Brand);
    }

    private async Task<int> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FamilyPrefix + brand.Id;
        var families = await Call<IReadOnlyList<ProductFamilyResponse>, RawError>(() =>
            _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        var found = families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle && f.ArchivedAt == null);
        if (found?.Id != null) return found.Id.Value;

        try
        {
            var created = await Call<ProductFamilyResponse, CreateProductFamilyError>(() =>
                _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle }
                    }
                }, cancellationToken: ct));
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned no product family.");
        }
        catch (BillingException ex) when (ex.Ambiguous)
        {
            var again = await Call<IReadOnlyList<ProductFamilyResponse>, RawError>(() =>
                _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: CancellationToken.None));
            var f = again.Select(x => x.ProductFamily).FirstOrDefault(x => x?.Handle == handle);
            return f?.Id ?? throw ex;
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "A currency is required.");
        if (price == null || price < 0) throw new BillingException(400, "A price of zero or more is required.");
        currency = currency.Trim().ToUpperInvariant();

        var set = await LoadOfferedPlansAsync(ct);
        if (set.Plans.All(p => p.Id != planId))
            throw set.Truncated
                ? new BillingException(503, "The plan list is too large to check right now.")
                : new BillingException(404, $"Plan {planId} was not found.");

        var site = await Call<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: ct));
        if (string.Equals(site.Site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the site's main currency; the plan price already covers it.");
        if (site.Site?.NonPrimaryCurrencies is { Count: > 0 } enabled && !enabled.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(422, $"{currency} is not a currency enabled on the billing site (enabled: {string.Join(", ", site.Site?.NonPrimaryCurrencies ?? new List<string>())}; main currency: {site.Site?.Currency}).");

        var product = (await Call<ProductResponse, RawError>(() =>
            _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");

        async Task<IReadOnlyList<CurrencyPrice>> ReadPricesAsync(CancellationToken token)
        {
            var pp = await Call<ProductPricePointResponse, RawError>(() =>
                _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(planId),
                    PricePointId = PricePointIdModel.Int(pricePointId),
                    CurrencyPrices = true
                }, cancellationToken: token));
            return pp.PricePoint.CurrencyPrices ?? new List<CurrencyPrice>();
        }

        var existing = (await ReadPricesAsync(ct)).FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        try
        {
            if (existing?.Id != null)
            {
                await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() =>
                    _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price.Value }]
                        }
                    }, cancellationToken: ct));
            }
            else
            {
                if (decimal.Truncate(price.Value) != price.Value)
                    throw new BillingException(422, "A first price for a currency must be a whole amount.");
                await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() =>
                    _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: ct));
            }
        }
        catch (BillingException ex) when (ex.Ambiguous)
        {
            _logger.LogWarning("Currency price write outcome unknown for plan {Plan}; re-reading", planId);
        }

        var check = (await ReadPricesAsync(CancellationToken.None)).FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        if (check?.Price == null || (decimal)check.Price.Value != price.Value)
            throw new BillingException(502, "Maxio did not store the requested price.");
        return new CurrencyPriceDto(planId, currency, (decimal)check.Price.Value);
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly? date, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        if (date == null) throw new BillingException(400, "A date (YYYY-MM-DD) is required.");
        if (date.Value <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(422, "The next billing date must be in the future.");

        var sub = await ReadSubscriptionAsync(id, ct);
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired || sub.State == SubscriptionState.OnHold
            || sub.State == SubscriptionState.AwaitingSignup || sub.State == SubscriptionState.TrialEnded || sub.State == SubscriptionState.Unpaid
            || sub.State == SubscriptionState.Paused || sub.State == SubscriptionState.Pending || sub.State == SubscriptionState.FailedToCreate)
            throw new BillingException(409, $"A subscription that is {StateName(sub)} is not billed, so it has no billing date to set.");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new BillingException(409, "The subscription uses calendar billing (a snap day); its billing date cannot be set directly.");

        var at = new DateTimeOffset(date.Value.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        try
        {
            await Call<SubscriptionResponse, UpdateSubscriptionError>(() =>
                _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, cancellationToken: ct));
        }
        catch (BillingException ex) when (ex.Ambiguous)
        {
            _logger.LogWarning("Next billing date write outcome unknown for {Id}; re-reading", id);
        }

        var after = await ReadSubscriptionAsync(id, CancellationToken.None);
        if (after.NextAssessmentAt == null || DateOnly.FromDateTime(after.NextAssessmentAt.Value.Date) != date.Value)
            throw new BillingException(502, "Maxio did not set the requested next billing date.");
        return await ToDtoAsync(after, ct);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var res = await Call<SubscriptionResponse, RawError>(() =>
                _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
            return res.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, $"Subscription {id} was not found.");
        }
    }

    private async Task<Subscription> LoadOwnedAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var customerRef = CustomerReference(user);
        var sub = await ReadSubscriptionAsync(id, ct);
        if (!string.Equals(sub.Customer?.Reference, customerRef, StringComparison.Ordinal))
            throw new BillingException(404, $"Subscription {id} was not found.");
        return sub;
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription sub, CancellationToken ct)
    {
        var paid = await IsPaidAsync(sub, ct);
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.Value ?? "unknown", sub.Product?.Handle ?? string.Empty, sub.Product?.Name,
            paid, sub.BalanceInCents, sub.NextAssessmentAt, sub.CanceledAt, sub.Currency);
    }

    /// <summary>paid is derived: false when any balance or open invoice amount is still due.</summary>
    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents > 0) return false;
        if (sub.State == SubscriptionState.PastDue || sub.State == SubscriptionState.Unpaid || sub.State == SubscriptionState.SoftFailure)
            return false;

        for (var page = 1; page <= 10; page++)
        {
            var pageNo = page;
            var res = await Call<ListInvoicesResponse, RawError>(() =>
                _client.Invoices.ListInvoices(new ListInvoicesRequest { SubscriptionId = sub.Id, Page = pageNo, PerPage = PerPage }, cancellationToken: ct));
            foreach (var inv in res.Invoices)
            {
                if (inv.Status != InvoiceStatus.Open && inv.Status != InvoiceStatus.Pending && inv.Status != InvoiceStatus.Processing) continue;
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            }
            if (res.Invoices.Count < PerPage)
            {
                if (sub.BalanceInCents == null && page == 1 && res.Invoices.Count == 0)
                    throw new BillingException(502, "Maxio did not report a balance for the subscription.");
                return true;
            }
        }
        throw new BillingException(502, "The invoice history is too large to evaluate.");
    }

    private async Task EnsureCustomerAsync(ClaimsPrincipal user, string customerRef, CancellationToken ct)
    {
        try
        {
            await Call<CustomerResponse, RawError>(() =>
                _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = customerRef }, cancellationToken: ct));
            return;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { }

        var name = user.Identity!.Name!;
        var appUser = await _users.FindByNameAsync(name) ?? throw new BillingException(401, "The signed-in user no longer exists.");
        var email = appUser.Email ?? name;
        var first = email.Split('@')[0];
        try
        {
            await Call<CustomerResponse, CreateCustomerError>(() =>
                _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = customerRef }
                    }
                }, cancellationToken: ct));
        }
        catch (BillingException ex) when (ex.Ambiguous || ex.StatusCode == 422)
        {
            // an unknown outcome, or a racing create: the customer must exist now, so look it up again
            await Call<CustomerResponse, RawError>(() =>
                _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = customerRef }, cancellationToken: CancellationToken.None));
        }
    }

    private async Task TakeClaimAsync(SubscriptionClaim claim, string conflictMessage, CancellationToken ct)
    {
        _db.SubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, conflictMessage);
        }
    }

    private async Task ReleaseClaimAsync(SubscriptionClaim claim)
    {
        _db.ChangeTracker.Clear();
        var existing = await _db.SubscriptionClaims.FindAsync(claim.CustomerReference, claim.PlanHandle);
        if (existing != null)
        {
            _db.SubscriptionClaims.Remove(existing);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private static string CustomerReference(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token does not identify a user.");
        return CustomerPrefix + name.Trim().ToLowerInvariant();
    }

    private static string StateName(Subscription s) => s.State?.Value ?? "in an unknown state";

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private static CancellationTokenSource Bounded(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>One catch ladder for every SDK call: Maxio failures become caller-safe BillingExceptions.</summary>
    private async Task<T> Call<T, TError>(Func<Task<T>> call) where TError : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            throw Map((int)ex.StatusCode, Describe(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogError(ex, "Maxio answered with a body the SDK could not read");
            throw new BillingException(502, "Maxio returned a response that could not be processed.", ok, ex);
        }
        catch (ApiException ex)
        {
            throw Map((int)ex.StatusCode, "Maxio refused the request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "Maxio did not answer in time.", true, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio call failed to connect");
            throw new BillingException(502, "Maxio could not be reached.", true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new BillingException(500, "Billing is not configured correctly.", false, ex);
        }
    }

    private BillingException Map(int status, string detail, Exception ex)
    {
        if (status is 401 or 403)
        {
            _logger.LogError(ex, "Maxio rejected our credentials ({Status})", status);
            return new BillingException(500, "Billing is not configured correctly.", false, ex);
        }
        if (status == 429) return new BillingException(503, "Billing is busy right now; try again shortly.", false, ex);
        if (status is >= 400 and < 500)
        {
            _logger.LogWarning("Maxio answered {Status}: {Detail}", status, detail);
            return new BillingException(status, detail == "Maxio refused the request." ? $"Maxio refused the request (HTTP {status}) without giving a reason; check the values sent against the billing site configuration." : detail, false, ex);
        }
        _logger.LogError(ex, "Maxio answered {Status}", status);
        return new BillingException(502, "Billing system error.", false, ex);
    }

    private static string Describe(object? error)
    {
        try
        {
            return error switch
            {
                null => "Maxio refused the request.",
                RawError raw => TrimBody(raw.ReadAsString()),
                _ => TrimBody(JsonSerializer.Serialize(error, error.GetType()))
            };
        }
        catch
        {
            return "Maxio refused the request.";
        }
    }

    private static string TrimBody(string? s) =>
        string.IsNullOrWhiteSpace(s) || s is "{}" or "[]" or "null" ? "Maxio refused the request." : (s.Length > 400 ? s[..400] : s);
}
