using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, int? Interval, string? IntervalUnit, string? Brand);
public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, long? BalanceInCents, bool? Paid, DateTimeOffset? CurrentPeriodEndsAt);
public record UsageRow(long? Id, string? Memo, DateTimeOffset? CreatedAt, string? Quantity, int? OverageQuantity);
public record ComponentUsage(int ComponentId, string? Name, string? UnitName, IReadOnlyList<UsageRow> Usages, bool Truncated);
public record UsageDay(DateOnly Date, IReadOnlyList<ComponentUsage> Components, bool Truncated);

/// <summary>
/// All calls to Maxio (the billing system of record) made by the PublicApi endpoints. Throws
/// <see cref="BillingException"/> (4xx/5xx with a reason) for anything the app cannot carry out.
/// </summary>
public sealed class MaxioBillingService
{
    /// <summary>The caller's total budget for one request, enforced on every SDK call of the request.</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    public const string BRAND_FAMILY_PREFIX = "eshop-brand-";
    private const int PageSize = 200;
    private const int MaxPlanPages = 10;
    private const int MaxUsagePages = 25;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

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

    public async Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        using var budget = new Budget(ct);
        return await ListPlansCoreAsync(budget.Token);
    }

    private async Task<PlanList> ListPlansCoreAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await CallB(t => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: t), ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p is null || string.IsNullOrEmpty(p.Handle) || p.ArchivedAt != null || p.Id is null) continue;
                var family = p.ProductFamily?.Handle;
                var brand = family != null && family.StartsWith(BRAND_FAMILY_PREFIX, StringComparison.Ordinal)
                    ? p.ProductFamily?.Name : null;
                plans.Add(new PlanDto(p.Id.Value, p.Handle!, p.Name ?? p.Handle!, p.PriceInCents ?? 0, p.Interval,
                    p.IntervalUnit?.Value, brand));
            }
            if (batch.Count < PageSize) break;
            if (page == MaxPlanPages) truncated = true;
        }
        return new PlanList(plans, truncated);
    }

    private async Task<PlanDto> RequirePlanByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var list = await ListPlansCoreAsync(ct);
        var plan = list.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        if (list.Truncated) throw new BillingException(409, "Plan lookup incomplete: too many plans to verify the handle.");
        throw new BillingException(404, $"Unknown plan '{handle}'.");
    }

    // -------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string caller, string? planHandle, CancellationToken ct)
    {
        using var budget = new Budget(ct);
        var t = budget.Token;
        var plan = await RequirePlanByHandleAsync(planHandle, t);

        var site = (await CallB(x => _client.Sites.ReadSite(cancellationToken: x), t)).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var key = $"subscription:{caller}:{plan.Handle}";
        var reference = Guid.NewGuid().ToString("N");
        var claim = await TryClaimAsync(key, "subscription", reference);
        if (claim is null)
        {
            var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, t);
            if (existing?.ExternalId != null)
            {
                throw new BillingException(409, $"You already have subscription {existing.ExternalId} to plan '{plan.Handle}'; restart or switch it instead.");
            }
            // A claim with no result: an earlier attempt of ours did not settle. Ask Maxio by its reference.
            var found = existing?.ExternalReference is { } r ? await FindByReferenceAsync(r, t) : null;
            if (found?.Id != null)
            {
                await SetClaimExternalIdAsync(key, found.Id.Value);
                throw new BillingException(409, $"You already have subscription {found.Id} to plan '{plan.Handle}'.");
            }
            if (existing != null && DateTime.UtcNow - existing.CreatedAtUtc > StaleClaim)
            {
                await ReleaseClaimAsync(key);
                claim = await TryClaimAsync(key, "subscription", reference);
            }
            if (claim is null)
            {
                throw new BillingException(409, $"A subscription to plan '{plan.Handle}' is already being created for you.");
            }
        }

        try
        {
            var customerId = await EnsureCustomerAsync(caller, t);
            SubscriptionResponse created;
            try
            {
                created = await CallA<SubscriptionResponse, CreateSubscriptionError>(x => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = reference
                            }
                        }
                    }, cancellationToken: x), e => Json(e.TryGetErrorListResponse1(out var v) ? v : null), t);
            }
            catch (MaxioUnknownOutcome ex)
            {
                // The write may have landed: settle it by the reference we sent.
                var found = await TrySettleAsync(() => FindByReferenceAsync(reference, t));
                if (found?.Id == null)
                {
                    _logger.LogError(ex, "CreateSubscription outcome unknown for claim {Key}; claim kept for the next request", key);
                    throw;
                }
                created = new SubscriptionResponse { Subscription = found };
            }

            var id = created.Subscription?.Id ?? throw new MaxioUnknownOutcome("Maxio did not return the new subscription id.");
            await SetClaimExternalIdAsync(key, id);
            return await ViewAsync(created.Subscription!, t);
        }
        catch (MaxioRefusal)
        {
            await ReleaseClaimAsync(key);
            throw;
        }
    }

    private async Task<int> EnsureCustomerAsync(string caller, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(caller, ct);
        if (existing != null) return existing.Value;

        var key = $"customer:{caller}";
        var claim = await TryClaimAsync(key, "customer", caller);
        if (claim is null)
        {
            // Another request is making (or made) the customer: re-read instead of creating again.
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(300, ct);
                existing = await FindCustomerAsync(caller, ct);
                if (existing != null) return existing.Value;
            }
            var stale = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (stale != null && DateTime.UtcNow - stale.CreatedAtUtc > StaleClaim)
            {
                await ReleaseClaimAsync(key);
                claim = await TryClaimAsync(key, "customer", caller);
            }
            if (claim is null) throw new BillingException(409, "Your billing profile is being created; try again shortly.");
        }

        var user = await _users.FindByNameAsync(caller);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            await ReleaseClaimAsync(key);
            throw new BillingException(422, "Your account has no email address, which billing requires.");
        }
        var first = caller.Contains('@') ? caller[..caller.IndexOf('@')] : caller;
        if (first.Length == 0) first = "Shopper";

        try
        {
            var created = await CallA<CustomerResponse, CreateCustomerError>(x => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = caller }
                    }
                }, cancellationToken: x), e => Json(e.TryGetCustomerErrorResponse1(out var v) ? v : null), ct);
            var id = created.Customer.Id ?? throw new MaxioUnknownOutcome("Maxio did not return the customer id.");
            await SetClaimExternalIdAsync(key, id);
            return id;
        }
        catch (MaxioRefusal)
        {
            // Remedy: the customer may exist already (made by another request): use what the re-read finds.
            var found = await FindCustomerAsync(caller, ct);
            if (found != null) { await SetClaimExternalIdAsync(key, found.Value); return found.Value; }
            await ReleaseClaimAsync(key);
            throw;
        }
        catch (MaxioUnknownOutcome)
        {
            var found = await TrySettleAsync(() => FindCustomerAsync(caller, ct));
            if (found != null) { await SetClaimExternalIdAsync(key, found.Value); return found.Value; }
            throw;
        }
    }

    private async Task<int?> FindCustomerAsync(string caller, CancellationToken ct)
    {
        try
        {
            var r = await CallB(x => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = caller }, cancellationToken: x), ct);
            return r.Customer?.Reference == caller ? r.Customer.Id : null;
        }
        catch (MaxioRefusal ex) when (ex.UpstreamStatus == 404)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await CallA<SubscriptionResponse, FindSubscriptionError>(x => _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: x), _ => null, ct);
            return r.Subscription;
        }
        catch (MaxioRefusal ex) when (ex.UpstreamStatus == 404)
        {
            return null;
        }
    }

    // ----------------------------------------------------------- read / state

    public async Task<SubscriptionDto> GetSubscriptionAsync(string caller, int id, CancellationToken ct)
    {
        using var budget = new Budget(ct);
        var sub = await OwnedAsync(id, caller, budget.Token);
        return await ViewAsync(sub, budget.Token, requirePaid: true);
    }

    public Task<SubscriptionDto> PauseAsync(string caller, int id, CancellationToken ct) =>
        TransitionAsync(caller, id, ct,
            precheck: _ => null,
            write: x => CallA<SubscriptionResponse, PauseSubscriptionError>(t => _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => Json(e.TryGetErrorListResponse1(out var v) ? v : null), x),
            satisfied: s => s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Paused);

    public Task<SubscriptionDto> ResumeAsync(string caller, int id, CancellationToken ct) =>
        TransitionAsync(caller, id, ct,
            precheck: s => s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Paused ? null : $"Only a paused subscription can be resumed (state is {s.State}).",
            write: x => CallA<SubscriptionResponse, ResumeSubscriptionError>(t => _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => Json(e.TryGetErrorListResponse1(out var v) ? v : null), x),
            satisfied: s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing);

    public Task<SubscriptionDto> CancelAsync(string caller, int id, CancellationToken ct) =>
        TransitionAsync(caller, id, ct,
            precheck: _ => null,
            write: x => CallA<SubscriptionResponse, CancelSubscriptionError>(t => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => Json(e.TryGetCancelSubscriptionErrorResponse(out var v) ? v : null), x),
            satisfied: s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> RestartAsync(string caller, int id, CancellationToken ct) =>
        TransitionAsync(caller, id, ct,
            precheck: s => s.State == SubscriptionState.Canceled ? null : $"Only a canceled subscription can be restarted (state is {s.State}).",
            write: x => ReactivateAsync(id, x),
            satisfied: s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing);

    private Task<SubscriptionResponse> ReactivateAsync(int id, CancellationToken ct) =>
        CallA<SubscriptionResponse, ReactivateSubscriptionError>(t => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true }
            }, cancellationToken: t), e => Json(e.TryGetErrorListResponse1(out var v) ? v : null), ct);

    /// <summary>precheck -> write; a refusal or unknown outcome is settled by re-reading the state once.</summary>
    private async Task<SubscriptionDto> TransitionAsync(string caller, int id, CancellationToken ct,
        Func<Subscription, string?> precheck,
        Func<CancellationToken, Task<SubscriptionResponse>> write,
        Func<Subscription, bool> satisfied)
    {
        using var budget = new Budget(ct);
        var t = budget.Token;
        var sub = await OwnedAsync(id, caller, t);
        if (precheck(sub) is { } why) throw new BillingException(409, why);
        try
        {
            var r = await write(t);
            return await ViewAsync(r.Subscription ?? sub, t);
        }
        catch (Exception ex) when (ex is MaxioRefusal or MaxioUnknownOutcome)
        {
            // Remedy / settle: the state may already be what the caller asked for.
            var now = ex is MaxioUnknownOutcome ? await TrySettleAsync(() => ReadNullableAsync(id, t)) : await ReadAsync(id, t);
            if (now != null && satisfied(now)) return await ViewAsync(now, t);
            throw;
        }
    }

    // ------------------------------------------------------------------ switch

    public async Task<SubscriptionDto> SwitchAsync(string caller, int id, string? planHandle, CancellationToken ct)
    {
        using var budget = new Budget(ct);
        var t = budget.Token;
        var plan = await RequirePlanByHandleAsync(planHandle, t);
        var sub = await OwnedAsync(id, caller, t);
        var onTarget = string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal);
        var state = sub.State;

        if (onTarget && state != SubscriptionState.Canceled)
            throw new BillingException(409, $"The subscription is already on plan '{plan.Handle}'.");

        try
        {
            // A canceled subscription is brought back first: migration refuses it, and switching must put the
            // shopper on the new plan.
            if (state == SubscriptionState.Canceled)
            {
                sub = (await ReactivateAsync(id, t)).Subscription ?? await ReadAsync(id, t);
                if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal)) return await ViewAsync(sub, t);
                state = sub.State;
            }

            if (state == SubscriptionState.Active || state == SubscriptionState.Trialing)
            {
                var done = await MigrateAsync(id, plan, preservePeriod: true, t);
                return await ViewAsync(done, t);
            }

            return await ViewAsync(await UpdateProductAsync(id, plan, t), t);
        }
        catch (MaxioUnknownOutcome)
        {
            var now = await TrySettleAsync(() => ReadNullableAsync(id, t));
            if (now != null && string.Equals(now.Product?.Handle, plan.Handle, StringComparison.Ordinal)) return await ViewAsync(now, t);
            throw;
        }
    }

    private async Task<Subscription> UpdateProductAsync(int id, PlanDto plan, CancellationToken ct)
    {
        var updated = await CallA<SubscriptionResponse, UpdateSubscriptionError>(x => _client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
            }, cancellationToken: x), e => Json(e.TryGetErrorListResponse1(out var v) ? v : null), ct);
        return updated.Subscription ?? await ReadAsync(id, ct);
    }

    private async Task<Subscription> MigrateAsync(int id, PlanDto plan, bool preservePeriod, CancellationToken ct)
    {
        try
        {
            var r = await CallA<SubscriptionResponse, MigrateSubscriptionProductError>(x => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = preservePeriod }
                    }
                }, cancellationToken: x), e => Json(e.TryGetErrorListResponse1(out var v) ? v : null), ct);
            return r.Subscription ?? await ReadAsync(id, ct);
        }
        catch (MaxioRefusal)
        {
            // Remedy: decide from the state the re-read shows, never from the status alone.
            var now = await ReadAsync(id, ct);
            if (string.Equals(now.Product?.Handle, plan.Handle, StringComparison.Ordinal)) return now;   // an identical request already switched it
            if (preservePeriod && (now.State == SubscriptionState.Active || now.State == SubscriptionState.Trialing))
            {
                return await MigrateAsync(id, plan, preservePeriod: false, ct);                            // proration refused: once more, full period
            }
            if (now.State != SubscriptionState.Active && now.State != SubscriptionState.Trialing)
            {
                return await UpdateProductAsync(id, plan, ct);                                             // a state migration does not accept
            }
            throw;
        }
    }

    // ------------------------------------------------------------------- usage

    public async Task<UsageDay> UsageForDayAsync(string caller, int id, DateOnly date, CancellationToken ct)
    {
        using var budget = new Budget(ct);
        var t = budget.Token;
        await OwnedAsync(id, caller, t);

        var components = await CallB(x => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: x), t);

        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);   // until_date is taken as midnight, so it is the day after the last day wanted
        var result = new List<ComponentUsage>();
        var anyTruncated = false;

        foreach (var c in components.Select(x => x.Component).Where(c => c != null && c.ComponentId != null
                     && c.ArchivedAt == null && c.Kind == ComponentKind.MeteredComponent))
        {
            var rows = new List<UsageRow>();
            var truncated = false;
            for (var page = 1; page <= MaxUsagePages; page++)
            {
                var batch = await CallB(x => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize
                    }, cancellationToken: x), t);
                foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                {
                    rows.Add(new UsageRow(u!.Id, u.Memo, u.CreatedAt, QuantityText(u.Quantity), u.OverageQuantity));
                }
                if (batch.Count < PageSize) break;
                if (page == MaxUsagePages) truncated = true;
            }
            anyTruncated |= truncated;
            result.Add(new ComponentUsage(c!.ComponentId!.Value, c.Name, c.UnitName, rows, truncated));
        }
        return new UsageDay(date, result, anyTruncated);
    }

    private static string? QuantityText(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q is null) return null;
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return q.TryGetUnknown(out var raw) ? raw.ToString() : null;
    }

    // ---------------------------------------------------------------- admin

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, int? catalogBrandId, string? brandName, CancellationToken ct)
    {
        using var budget = new Budget(ct);
        var t = budget.Token;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        if (catalogBrandId is null && string.IsNullOrWhiteSpace(brandName)) throw new BillingException(400, "A catalog brand is required (catalogBrandId or brand).");

        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(t);
        var brand = catalogBrandId != null
            ? brands.FirstOrDefault(b => b.Id == catalogBrandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brandName!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null) throw new BillingException(404, "The brand is not one of the shop's catalog brands.");

        var cents = (long)Math.Round(monthlyPrice.Value * 100m, MidpointRounding.AwayFromZero);
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        var familyId = await EnsureFamilyAsync(brand, t);

        var key = $"plan:{handle}";
        var claim = await TryClaimAsync(key, "plan", handle);
        if (claim is null) throw new BillingException(409, $"A plan named '{name}' (handle '{handle}') already exists or is being created.");

        try
        {
            ProductResponse created;
            try
            {
                created = await CallA<ProductResponse, CreateProductError>(x => _client.Products.CreateProduct(
                    new CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Handle = handle,
                                Description = name.Trim(),
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false
                            }
                        }
                    }, cancellationToken: x), e => Json(e.TryGetErrorListResponse1(out var v) ? v : null), t);
            }
            catch (MaxioUnknownOutcome)
            {
                var found = await TrySettleAsync(() => ReadProductByHandleAsync(handle, t));
                if (found is null) throw;
                created = new ProductResponse { Product = found };
            }
            await SetClaimExternalIdAsync(key, created.Product.Id ?? 0);
            return new PlanDto(created.Product.Id ?? 0, created.Product.Handle ?? handle, created.Product.Name ?? name, created.Product.PriceInCents ?? cents,
                created.Product.Interval, created.Product.IntervalUnit?.Value, brand.Brand);
        }
        catch (MaxioRefusal)
        {
            await ReleaseClaimAsync(key);
            throw;
        }
    }

    private async Task<Product?> ReadProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await CallB(x => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: x), ct)).Product;
        }
        catch (MaxioRefusal ex) when (ex.UpstreamStatus == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = BRAND_FAMILY_PREFIX + brand.Id.ToString(CultureInfo.InvariantCulture);
        var found = await FindFamilyAsync(handle, ct);
        if (found != null) return found.Value;

        var key = $"family:{brand.Id}";
        var claim = await TryClaimAsync(key, "family", handle);
        if (claim is null)
        {
            for (var i = 0; i < 3 && found == null; i++)
            {
                await Task.Delay(300, ct);
                found = await FindFamilyAsync(handle, ct);
            }
            if (found != null) return found.Value;
            var stale = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (stale != null && DateTime.UtcNow - stale.CreatedAtUtc > StaleClaim)
            {
                await ReleaseClaimAsync(key);
                claim = await TryClaimAsync(key, "family", handle);
            }
            if (claim is null) throw new BillingException(409, "The brand's product family is being created; try again shortly.");
        }

        try
        {
            var created = await CallA<ProductFamilyResponse, CreateProductFamilyError>(x => _client.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle, Description = $"Plans of the {brand.Brand} brand" }
                    }
                }, cancellationToken: x), e => Json(e.TryGetErrorListResponse1(out var v) ? v : null), ct);
            var id = created.ProductFamily?.Id ?? throw new MaxioUnknownOutcome("Maxio did not return the product family id.");
            await SetClaimExternalIdAsync(key, id);
            return id;
        }
        catch (Exception ex) when (ex is MaxioRefusal or MaxioUnknownOutcome)
        {
            // Remedy: the handle may have been taken by another request just now: use the family it made.
            int? again = null;
            try { again = await FindFamilyAsync(handle, ct); } catch (BillingException) when (ex is MaxioUnknownOutcome) { }
            if (again != null) { await SetClaimExternalIdAsync(key, again.Value); return again.Value; }
            if (ex is MaxioRefusal) await ReleaseClaimAsync(key);
            throw;
        }
    }

    private async Task<int?> FindFamilyAsync(string handle, CancellationToken ct)
    {
        var families = await CallB(x => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: x), ct);
        return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
    }

    public async Task<object> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        using var budget = new Budget(ct);
        var t = budget.Token;
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price is null || price < 0) throw new BillingException(400, "price must be zero or more.");
        currency = currency.Trim().ToUpperInvariant();

        var plans = await ListPlansCoreAsync(t);
        if (!plans.Plans.Any(p => p.Id == planId))
            throw new BillingException(plans.Truncated ? 409 : 404, plans.Truncated ? "Plan lookup incomplete." : $"Unknown plan {planId}.");

        var site = (await CallB(x => _client.Sites.ReadSite(cancellationToken: x), t)).Site;
        var allowed = site.NonPrimaryCurrencies ?? new List<string>();
        if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"Currency '{currency}' is not one of the site's additional currencies ({string.Join(", ", allowed)}).");

        var product = (await CallB(x => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: x), t)).Product;
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");

        var key = $"currency:{planId}:{currency}";
        var claim = await TryClaimAsync(key, "currency", currency);
        if (claim is null) throw new BillingException(409, "A price for this plan and currency is being set; try again shortly.");
        try
        {
            var point = await ReadPricePointAsync(planId, pricePointId, t);
            if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
                throw new BillingException(409, "The plan has a trial or setup fee; every such role needs its own currency price, which this endpoint does not take.");

            var existing = point.CurrencyPrices?.FirstOrDefault(c =>
                string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
            try
            {
                if (existing?.Id is int entryId)
                {
                    await CallA<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(x => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = entryId, Price = (double)price.Value }]
                            }
                        }, cancellationToken: x), e => Json(e.TryGetErrorArrayMapResponse1(out var v) ? v : null), t);
                }
                else
                {
                    if (price.Value != Math.Truncate(price.Value))
                        throw new BillingException(422, "A new currency price must be a whole amount.");
                    await CallA<CurrencyPricesResponse, CreateProductCurrencyPricesError>(x => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }]
                            }
                        }, cancellationToken: x), e => Json(e.TryGetErrorArrayMapResponse1(out var v) ? v : null), t);
                }
            }
            catch (MaxioUnknownOutcome)
            {
                var after = await TrySettleAsync(() => ReadPricePointNullableAsync(planId, pricePointId, t));
                var hit = after?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
                if (hit?.Price is not double got || Math.Abs(got - (double)price.Value) > 0.0001) throw;
            }

            var final = await ReadPricePointAsync(planId, pricePointId, t);
            var entry = final.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
            return new { planId, currency, price = entry?.Price, formattedPrice = entry?.FormattedPrice };
        }
        finally
        {
            await ReleaseClaimAsync(key);   // a later update of the same price is legitimate
        }
    }

    private async Task<ProductPricePoint> ReadPricePointAsync(int planId, int pricePointId, CancellationToken ct) =>
        (await CallB(x => _client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: x), ct)).PricePoint;

    private async Task<ProductPricePoint?> ReadPricePointNullableAsync(int planId, int pricePointId, CancellationToken ct) =>
        await ReadPricePointAsync(planId, pricePointId, ct);

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct)
    {
        using var budget = new Budget(ct);
        var t = budget.Token;
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow)) throw new BillingException(422, "The next billing date must be in the future.");

        Subscription sub;
        try { sub = await ReadAsync(id, t); }
        catch (MaxioRefusal ex) when (ex.UpstreamStatus == 404) { throw new BillingException(404, "Subscription not found."); }
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription in state '{sub.State}' is not billed on a date; only active or trialing subscriptions have a next billing date.");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new BillingException(409, "This subscription uses calendar billing (snap day); its billing date cannot be set directly.");

        var at = new DateTimeOffset(date.Year, date.Month, date.Day, 12, 0, 0, TimeSpan.Zero);
        try
        {
            await CallA<SubscriptionResponse, UpdateSubscriptionError>(x => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, cancellationToken: x), e => Json(e.TryGetErrorListResponse1(out var v) ? v : null), t);
        }
        catch (MaxioUnknownOutcome)
        {
            var now = await TrySettleAsync(() => ReadNullableAsync(id, t));
            if (now?.CurrentPeriodEndsAt is not { } ends || DateOnly.FromDateTime(ends.DateTime) != date) throw;
        }

        // The response does not carry next_billing_at: verify through the period end.
        var after = await ReadAsync(id, t);
        if (after.CurrentPeriodEndsAt is not { } e2 || DateOnly.FromDateTime(e2.DateTime) != date)
            throw new BillingException(409, $"Maxio accepted the request but the next billing date is {after.CurrentPeriodEndsAt:O}, not {date:yyyy-MM-dd}.");
        return await ViewAsync(after, t);
    }

    // --------------------------------------------------------------- helpers

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        var r = await CallB(x => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: x), ct);
        return r.Subscription ?? throw new MaxioUnknownOutcome("Maxio returned no subscription.");
    }

    private async Task<Subscription?> ReadNullableAsync(int id, CancellationToken ct) => await ReadAsync(id, ct);

    /// <summary>Ownership comes from Maxio: the subscription's customer reference is the caller's user name.</summary>
    private async Task<Subscription> OwnedAsync(int id, string caller, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadAsync(id, ct); }
        catch (MaxioRefusal ex) when (ex.UpstreamStatus == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!string.Equals(sub.Customer?.Reference, caller, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<SubscriptionDto> ViewAsync(Subscription s, CancellationToken ct, bool requirePaid = false)
    {
        bool? paid = null;
        if (requirePaid)
        {
            if (s.BalanceInCents is null) throw new BillingException(422, "The subscription's balance is unavailable, so whether it is paid cannot be told.");
            paid = s.BalanceInCents <= 0;
            if (paid == true)
            {
                var open = await CallB(x => _client.Invoices.ListInvoices(
                    new ListInvoicesRequest { SubscriptionId = s.Id, Status = InvoiceStatus.Open, PerPage = 1 }, cancellationToken: x), ct);
                if (open.Invoices.Count > 0) paid = false;
            }
        }
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.BalanceInCents, paid, s.CurrentPeriodEndsAt);
    }

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray();
        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private sealed class Budget : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        public Budget(CancellationToken ct)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _cts.CancelAfter(CallBudget);
        }
        public CancellationToken Token => _cts.Token;
        public void Dispose() => _cts.Dispose();
    }

    // ---------------------------------------------------------------- claims

    /// <summary>Writes the claim; the store refuses a second claim on the primary key. Null = already claimed.</summary>
    private async Task<MaxioClaim?> TryClaimAsync(string key, string kind, string? reference)
    {
        var claim = new MaxioClaim(key, kind, reference);
        _db.MaxioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync();
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.MaxioClaims.AsNoTracking().AnyAsync(c => c.Key == key)) return null;
            throw;
        }
    }

    private async Task SetClaimExternalIdAsync(string key, int externalId)
    {
        var claim = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim is null) return;
        claim.ExternalId = externalId;
        await _db.SaveChangesAsync();
    }

    private async Task ReleaseClaimAsync(string key)
    {
        var claim = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim is null) return;
        _db.MaxioClaims.Remove(claim);
        await _db.SaveChangesAsync();
    }

    // --------------------------------------------------- SDK error ladder

    /// <summary>Re-read after an unknown outcome; a failing re-read leaves the outcome unknown (null).</summary>
    private static async Task<T?> TrySettleAsync<T>(Func<Task<T>> reread)
    {
        try { return await reread(); }
        catch (BillingException) { return default; }
    }

    private static string? Json(object? body) =>
        body is null ? null : Trim(JsonSerializer.Serialize(body, body.GetType()));

    private static string Trim(string? s) => s is { Length: > 300 } ? s[..300] : s ?? string.Empty;

    private async Task<T> CallB<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try { return await call(ct); }
        catch (ApiException<RawError> ex) { throw ForStatus((int)ex.StatusCode, Trim(ex.Error.ReadAsString()), ex); }
        catch (Exception ex) when (Common(ex) is not null) { throw Common(ex)!; }
    }

    private async Task<T> CallA<T, TErr>(Func<CancellationToken, Task<T>> call, Func<TErr, string?> describe, CancellationToken ct)
        where TErr : ApiError
    {
        try { return await call(ct); }
        catch (ApiException<TErr> ex)
        {
            string? text = null;
            try { text = describe(ex.Error); } catch (Exception) { /* detail only */ }
            if (text is null && ex.Error.TryGetRawError(out var raw)) text = Trim(raw.ReadAsString());
            throw ForStatus((int)ex.StatusCode, text ?? $"HTTP {(int)ex.StatusCode}", ex);
        }
        catch (Exception ex) when (Common(ex) is not null) { throw Common(ex)!; }
    }

    private static BillingException ForStatus(int status, string reasons, Exception inner) =>
        status >= 500 ? new MaxioUnknownOutcome($"Maxio answered {status}.", inner) : new MaxioRefusal(status, reasons, inner);

    private BillingException? Common(Exception ex)
    {
        switch (ex)
        {
            case BillingException b: return b;
            case ResponseDeserializationException d:
                _logger.LogError(d, "Unreadable Maxio response (HTTP {Status})", (int)d.StatusCode);
                return ((int)d.StatusCode >= 200 && (int)d.StatusCode < 300) || (int)d.StatusCode >= 500
                    ? new MaxioUnknownOutcome("Maxio returned a response that could not be processed.", d)
                    : new MaxioRefusal((int)d.StatusCode, "(details unavailable)", d);
            case SdkTimeoutException t:
                _logger.LogError(t, "Maxio did not answer within {Timeout}", t.Timeout);
                return new MaxioUnknownOutcome("Maxio did not answer in time.", t);
            case SdkConnectionException c:
                _logger.LogError(c, "Maxio unreachable");
                return new MaxioUnknownOutcome("Maxio could not be reached.", c);
            case AuthSchemeException a:
                _logger.LogError(a, "Maxio credentials missing or unusable");
                return new BillingException((int)HttpStatusCode.BadGateway, "Billing is not available.", a);
            default: return null;
        }
    }
}
