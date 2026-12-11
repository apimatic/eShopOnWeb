using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using A = MaxioAdvancedBilling.Models.AnyOf;
using E = MaxioAdvancedBilling.Models.Enums;
using M = MaxioAdvancedBilling.Models;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public record PlanDto(int Id, string Handle, string Name, string? Description, long PriceInCents, int? Interval, string? IntervalUnit, int? BrandId, string? Brand);

public record SubscriptionDto(int Id, string? State, PlanRef? Plan, bool Paid, bool PaidInconclusive, DateTimeOffset? NextBillingAt, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);

public record PlanRef(int? Id, string? Handle, string? Name);

public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? UnitName, decimal Quantity, int Records, bool Truncated);

public record UsageDayResponse(string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

/// <summary>
/// The billing logic. Maxio is the system of record: every subscription is read back from Maxio, and
/// ownership is decided by the Maxio customer reference (the shopper's user name).
/// </summary>
public class BillingService
{
    private const int PAGE_SIZE = 200;
    private const int MAX_PLAN_PAGES = 50;
    private const int MAX_USAGE_PAGES = 25;
    private const int MAX_INVOICE_PAGES = 10;
    private static readonly TimeSpan ClaimStaleAfter = TimeSpan.FromMinutes(2);

    private readonly MaxioGateway _g;
    private readonly MaxioClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioGateway gateway, MaxioClaimStore claims, IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _g = gateway;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    private MaxioAdvancedBilling.MaxioAdvancedBillingClient Client => _g.Client;

    private static MaxioProblemException Problem(int status, string message) => new(status, message);

    private static string StateOf(M.Subscription s) => s.State?.Value ?? string.Empty;

    private static bool StateIn(M.Subscription s, params string[] states) => states.Contains(StateOf(s));

    // ------------------------------------------------------------------ plans

    private static PlanDto ToPlan(M.Product p)
    {
        int? brandId = null;
        string? brand = null;
        var family = p.ProductFamily;
        if (family?.Handle != null && family.Handle.StartsWith(BRAND_FAMILY_PREFIX, StringComparison.Ordinal)
            && int.TryParse(family.Handle[BRAND_FAMILY_PREFIX.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            brandId = id;
            brand = family.Name;
        }

        return new PlanDto(p.Id ?? 0, p.Handle ?? string.Empty, p.Name ?? string.Empty, p.Description, p.PriceInCents ?? 0,
            p.Interval, p.IntervalUnit?.Value, brandId, brand);
    }

    private const string BRAND_FAMILY_PREFIX = "eshop-brand-";

    /// <summary>Walks the live (non-archived) products. Truncated when the page cap was hit.</summary>
    public async Task<PlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MAX_PLAN_PAGES)
            {
                truncated = true;
                _logger.LogWarning("Plan list cut short at {Pages} pages", MAX_PLAN_PAGES);
                break;
            }

            var batch = await _g.Read(c => Client.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: c), ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p == null || string.IsNullOrWhiteSpace(p.Handle) || p.ArchivedAt != null || p.ProductFamily?.ArchivedAt != null)
                {
                    continue;
                }

                plans.Add(ToPlan(p));
            }

            if (batch.Count < PAGE_SIZE)
            {
                break;
            }
        }

        return new PlansResponse(plans, truncated);
    }

    /// <summary>The plan a shopper names must be one the plan list offers.</summary>
    private async Task<PlanDto> ResolveOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw Problem(400, "A plan handle is required.");
        }

        var list = await ListPlansAsync(ct);
        var plan = list.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan != null)
        {
            return plan;
        }

        if (list.Truncated)
        {
            throw Problem(503, "The plan list is too long to check right now. Try again later.");
        }

        throw Problem(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ------------------------------------------------------------------ customers

    private static string UserKey(string user) => user.Trim().ToLowerInvariant();

    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(user, ct);
        if (existing != null)
        {
            return existing.Value;
        }

        var claim = await _claims.TryClaimAsync($"customer:{UserKey(user)}", "creating", ct);
        if (claim == null)
        {
            // Someone else is creating this customer, or died doing it: wait for it, then take over a stale claim.
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(500, ct);
                var found = await FindCustomerAsync(user, ct);
                if (found != null)
                {
                    return found.Value;
                }
            }

            var stale = await _claims.GetAsync($"customer:{UserKey(user)}", ct);
            if (stale != null && DateTime.UtcNow - stale.CreatedUtc > ClaimStaleAfter)
            {
                claim = await _claims.TryTakeOverAsync(stale, "creating", ct);
            }

            if (claim == null)
            {
                throw Problem(409, "Your billing profile is being set up. Try again in a moment.");
            }
        }

        try
        {
            var (first, last, email) = NameParts(user);
            var created = await _g.Write<M.CustomerResponse, CreateCustomerError>(
                c => Client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new M.CreateCustomerRequest
                    {
                        Customer = new M.CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = user.Trim() }
                    }
                }, cancellationToken: c),
                async c =>
                {
                    var id = await FindCustomerAsync(user, c);
                    return id == null ? null : new M.CustomerResponse { Customer = new M.Customer { Id = id } };
                }, ct);
            var customerId = created.Customer.Id ?? throw Problem(502, "The billing system did not return a customer id.");
            _logger.LogInformation("Created Maxio customer {CustomerId}", customerId);
            return customerId;
        }
        finally
        {
            // The claim was only a lock: afterwards the customer is found by reference.
            await _claims.ReleaseAsync(claim, CancellationToken.None);
        }
    }

    private async Task<int?> FindCustomerAsync(string user, CancellationToken ct)
    {
        try
        {
            var found = await _g.Read(c => Client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = user.Trim() }, cancellationToken: c), ct);
            return found.Customer?.Id;
        }
        catch (MaxioProblemException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private static (string First, string Last, string Email) NameParts(string user)
    {
        var name = user.Trim();
        var email = name.Contains('@') ? name : $"{name}@eshop.invalid";
        var first = name.Split('@')[0];
        return (string.IsNullOrWhiteSpace(first) ? "Shopper" : first, "Shopper", email);
    }

    // ------------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        var plan = await ResolveOfferedPlanAsync(planHandle, ct);

        // No card details: collect by invoice (statement sites) or remittance (relationship invoicing sites).
        var site = await _g.Read(c => Client.Sites.ReadSite(cancellationToken: c), ct);
        var method = site.Site.RelationshipInvoicingEnabled == true ? E.CollectionMethod.Remittance : E.CollectionMethod.Invoice;

        var customerId = await EnsureCustomerAsync(user, ct);

        var key = $"subscribe:{UserKey(user)}:{plan.Handle}";
        var reference = "eshop-" + Guid.NewGuid().ToString("N");
        var claim = await _claims.TryClaimAsync(key, "ref:" + reference, ct);
        if (claim == null)
        {
            claim = await ReclaimAsync(key, plan.Handle, reference, ct);
        }

        M.SubscriptionResponse created;
        try
        {
            created = await _g.Write<M.SubscriptionResponse, CreateSubscriptionError>(
                c => Client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new M.CreateSubscriptionRequest
                    {
                        Subscription = new M.CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference
                        }
                    }
                }, cancellationToken: c),
                async c =>
                {
                    try
                    {
                        return await Client.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: c);
                    }
                    catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<FindSubscriptionError> ex) when ((int)ex.StatusCode == 404)
                    {
                        return null;
                    }
                }, ct);
        }
        catch (MaxioProblemException ex) when (!IsUnknownOutcome(ex))
        {
            // Maxio refused the call: nothing was created, so the claim is released.
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw;
        }

        var sub = created.Subscription ?? throw Problem(502, "The billing system did not return the subscription.");
        await _claims.CompleteAsync(claim, "sub:" + sub.Id, ct);
        _logger.LogInformation("Subscribed {User} to {Plan} as subscription {SubscriptionId}", user, plan.Handle, sub.Id);
        return await ToDtoAsync(sub, ct);
    }

    private static bool IsUnknownOutcome(MaxioProblemException ex) => ex.InnerException is MaxioUnknownOutcomeException;

    /// <summary>The claim for user x plan exists: refuse, unless it is stale or its subscription is no longer live.</summary>
    private async Task<ApplicationCore.Entities.MaxioClaim> ReclaimAsync(string key, string handle, string reference, CancellationToken ct)
    {
        var seen = await _claims.GetAsync(key, ct);
        if (seen == null)
        {
            var again = await _claims.TryClaimAsync(key, "ref:" + reference, ct);
            return again ?? throw Problem(409, "A subscription to this plan is being set up already.");
        }

        var result = seen.Result ?? string.Empty;
        if (result.StartsWith("sub:", StringComparison.Ordinal) && int.TryParse(result[4..], out var subId))
        {
            var live = await ReadSubscriptionOrNullAsync(subId, ct);
            if (live != null && !StateIn(live, "canceled", "expired") && live.Product?.Handle == handle)
            {
                throw Problem(409, "You already have a subscription to this plan.");
            }
        }
        else if (result.StartsWith("ref:", StringComparison.Ordinal))
        {
            var found = await FindByReferenceAsync(result[4..], ct);
            if (found?.Id != null)
            {
                await _claims.CompleteAsync(seen, "sub:" + found.Id, ct);
                if (!StateIn(found, "canceled", "expired") && found.Product?.Handle == handle)
                {
                    throw Problem(409, "You already have a subscription to this plan.");
                }
            }
            else if (DateTime.UtcNow - seen.CreatedUtc < ClaimStaleAfter)
            {
                throw Problem(409, "A subscription to this plan is being set up already.");
            }
        }

        var taken = await _claims.TryTakeOverAsync(seen, "ref:" + reference, ct);
        return taken ?? throw Problem(409, "A subscription to this plan is being set up already.");
    }

    private async Task<M.Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var found = await _g.Read<M.SubscriptionResponse, FindSubscriptionError>(c => Client.Subscriptions.FindSubscription(
                new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: c), ct);
            return found.Subscription;
        }
        catch (MaxioProblemException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ reading a subscription

    private async Task<M.Subscription?> ReadSubscriptionOrNullAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await _g.Read(c => Client.Subscriptions.ReadSubscription(
                new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct);
            return r.Subscription;
        }
        catch (MaxioProblemException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <summary>Every shopper route on a subscription goes through here: it must be the caller's own.</summary>
    private async Task<M.Subscription> LoadOwnedAsync(string user, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadSubscriptionOrNullAsync(subscriptionId, ct);
        if (sub == null || !string.Equals(sub.Customer?.Reference?.Trim(), user.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw Problem(404, "Subscription not found.");
        }

        return sub;
    }

    private Func<CancellationToken, Task<M.SubscriptionResponse?>> Reload(int id, Func<M.Subscription, bool> reached) =>
        async c =>
        {
            var s = await ReadSubscriptionOrNullAsync(id, c);
            return s != null && reached(s) ? new M.SubscriptionResponse { Subscription = s } : null;
        };

    private async Task<SubscriptionDto> ToDtoAsync(M.Subscription s, CancellationToken ct)
    {
        var (paid, inconclusive) = await IsPaidAsync(s, ct);
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value,
            new PlanRef(s.Product?.Id, s.Product?.Handle, s.Product?.Name), paid, inconclusive,
            s.NextAssessmentAt, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(user, id, ct);
        return await ToDtoAsync(sub, ct);
    }

    /// <summary>
    /// paid = the shopper owes nothing: no balance, no overdue state and no open invoice with money due.
    /// An inconclusive invoice walk answers false (and says so).
    /// </summary>
    private async Task<(bool Paid, bool Inconclusive)> IsPaidAsync(M.Subscription s, CancellationToken ct)
    {
        if (StateIn(s, "past_due", "unpaid", "soft_failure", "suspended"))
        {
            return (false, false);
        }

        if (s.BalanceInCents is null or > 0)
        {
            return (false, false);
        }

        for (var page = 1; page <= MAX_INVOICE_PAGES; page++)
        {
            var batch = await _g.Read(c => Client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest
            {
                SubscriptionId = s.Id,
                Status = E.InvoiceStatus.Open,
                Page = page,
                PerPage = PAGE_SIZE
            }, cancellationToken: c), ct);
            foreach (var inv in batch.Invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) ? due > 0 : true)
                {
                    return (false, false);
                }
            }

            if (batch.Invoices.Count < PAGE_SIZE)
            {
                return (true, false);
            }
        }

        _logger.LogWarning("Invoice walk for subscription {SubscriptionId} hit the page cap", s.Id);
        return (false, true);
    }

    // ------------------------------------------------------------------ state changes

    public async Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(user, id, ct);
        if (StateIn(sub, "on_hold"))
        {
            throw Problem(409, "The subscription is already paused.");
        }

        if (!StateIn(sub, "active", "trialing"))
        {
            throw Problem(409, $"A subscription that is '{StateOf(sub)}' cannot be paused.");
        }

        var r = await _g.Write<M.SubscriptionResponse, PauseSubscriptionError>(
            c => Client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest
            { SubscriptionId = id, Body = new M.PauseRequest() }, cancellationToken: c),
            Reload(id, s => StateIn(s, "on_hold")), ct);
        _logger.LogInformation("Paused subscription {SubscriptionId}", id);
        return await ToDtoAsync(r.Subscription ?? sub, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(user, id, ct);
        if (!StateIn(sub, "on_hold"))
        {
            throw Problem(409, "Only a paused subscription can be resumed.");
        }

        var r = await _g.Write<M.SubscriptionResponse, ResumeSubscriptionError>(
            c => Client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            Reload(id, s => StateIn(s, "active", "trialing")), ct);
        _logger.LogInformation("Resumed subscription {SubscriptionId}", id);
        return await ToDtoAsync(r.Subscription ?? sub, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(user, id, ct);
        if (StateIn(sub, "canceled"))
        {
            throw Problem(409, "The subscription is already canceled.");
        }

        var r = await _g.Write<M.SubscriptionResponse, CancelSubscriptionError>(
            c => Client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            Reload(id, s => StateIn(s, "canceled")), ct);
        _logger.LogInformation("Canceled subscription {SubscriptionId}", id);
        return await ToDtoAsync(r.Subscription ?? sub, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(user, id, ct);
        if (!StateIn(sub, "canceled"))
        {
            throw Problem(409, "Only a canceled subscription can be restarted.");
        }

        var r = await ReactivateAsync(id, ct);
        _logger.LogInformation("Restarted subscription {SubscriptionId}", id);
        return await ToDtoAsync(r.Subscription ?? sub, ct);
    }

    private Task<M.SubscriptionResponse> ReactivateAsync(int id, CancellationToken ct) =>
        _g.Write<M.SubscriptionResponse, ReactivateSubscriptionError>(
            c => Client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new M.ReactivateSubscriptionRequest { PreserveBalance = true }
            }, cancellationToken: c),
            Reload(id, s => !StateIn(s, "canceled")), ct);

    public async Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(user, id, ct);
        var target = await ResolveOfferedPlanAsync(planHandle, ct);
        if (string.Equals(sub.Product?.Handle, target.Handle, StringComparison.Ordinal))
        {
            throw Problem(409, "The subscription is already on this plan.");
        }

        Func<M.Subscription, bool> onTarget = s => s.Product?.Handle == target.Handle;
        M.SubscriptionResponse r;
        if (StateIn(sub, "active", "trialing"))
        {
            r = await MigrateAsync(id, target.Handle, onTarget, ct);
        }
        else if (StateIn(sub, "canceled"))
        {
            // Maxio only migrates a live subscription: bring a canceled one back first, then move it, so the shopper
            // ends up on the new plan.
            await ReactivateAsync(id, ct);
            r = await MigrateAsync(id, target.Handle, onTarget, ct);
        }
        else
        {
            r = await _g.Write<M.SubscriptionResponse, UpdateSubscriptionError>(
                c => Client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { ProductHandle = target.Handle } }
                }, cancellationToken: c), Reload(id, onTarget), ct);
        }

        var after = r.Subscription;
        if (after?.Product?.Handle != target.Handle)
        {
            after = await ReadSubscriptionOrNullAsync(id, ct);
        }

        _logger.LogInformation("Switched subscription {SubscriptionId} to {Plan}", id, target.Handle);
        return await ToDtoAsync(after ?? sub, ct);
    }

    private Task<M.SubscriptionResponse> MigrateAsync(int id, string handle, Func<M.Subscription, bool> onTarget, CancellationToken ct) =>
        _g.Write<M.SubscriptionResponse, MigrateSubscriptionProductError>(
            c => Client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new M.SubscriptionProductMigrationRequest
                {
                    Migration = new M.SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = false }
                }
            }, cancellationToken: c), Reload(id, onTarget), ct);

    // ------------------------------------------------------------------ usage

    public async Task<UsageDayResponse> UsageForDayAsync(string user, int id, string? dateText, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw Problem(400, "The date query parameter is required and must look like YYYY-MM-DD.");
        }

        await LoadOwnedAsync(user, id, ct);

        var components = await _g.Read(c => Client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c), ct);
        var metered = components
            .Select(x => x.Component)
            .Where(x => x?.ComponentId != null && x.Kind == E.ComponentKind.MeteredComponent)
            .ToList();

        var result = new List<UsageComponentDto>();
        var anyTruncated = false;
        foreach (var comp in metered)
        {
            decimal total = 0;
            var records = 0;
            var truncated = false;
            for (var page = 1; ; page++)
            {
                if (page > MAX_USAGE_PAGES)
                {
                    truncated = true;
                    break;
                }

                var batch = await _g.Read(c => Client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = A.SubscriptionIdOrReference.Int(id),
                    ComponentId = A.ComponentIdModel.Int(comp!.ComponentId!.Value),
                    // Widened: Maxio reads these as midnights in the site's time zone, which we are not told.
                    SinceDate = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    Page = page,
                    PerPage = PAGE_SIZE
                }, cancellationToken: c), ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    // CreatedAt carries the site's own UTC offset, so its date is the site-local calendar day.
                    if (u?.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day)
                    {
                        continue;
                    }

                    records++;
                    total += QuantityOf(u.Quantity);
                }

                if (batch.Count < PAGE_SIZE)
                {
                    break;
                }
            }

            anyTruncated |= truncated;
            result.Add(new UsageComponentDto(comp!.ComponentId!.Value, comp.ComponentHandle, comp.Name, comp.UnitName, total, records, truncated));
        }

        return new UsageDayResponse(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    }

    private static decimal QuantityOf(A.Quantity1? q)
    {
        if (q == null)
        {
            return 0;
        }

        if (q.TryGetInt(out var i))
        {
            return i;
        }

        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }

        return 0;
    }

    // ------------------------------------------------------------------ admin: plans

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, int? brandId, string? brandName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw Problem(422, "The plan name is required.");
        }

        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value)
        {
            throw Problem(422, "The monthly price must be greater than zero, with at most two decimals.");
        }

        var cents = decimal.ToInt64(monthlyPrice.Value * 100);

        // Each plan belongs to one of the brands in the shop's catalog.
        var brands = await _brands.ListAsync(ct);
        CatalogBrand? brand = brandId != null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brandName?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null)
        {
            throw Problem(422, "The brand must be one of the catalog brands: " + string.Join(", ", brands.Select(b => $"{b.Id}={b.Brand}")));
        }

        var familyId = await EnsureBrandFamilyAsync(brand, ct);

        var handle = Slug(name) + "-" + brand.Id.ToString(CultureInfo.InvariantCulture);
        var key = $"plan:{handle}";
        var claim = await _claims.TryClaimAsync(key, "creating", ct);
        if (claim == null)
        {
            var seen = await _claims.GetAsync(key, ct);
            var exists = await ProductByHandleOrNullAsync(handle, ct);
            if (exists != null || seen == null || DateTime.UtcNow - seen.CreatedUtc < ClaimStaleAfter)
            {
                throw Problem(409, $"A plan '{handle}' already exists or is being created.");
            }

            claim = await _claims.TryTakeOverAsync(seen, "creating", ct)
                    ?? throw Problem(409, $"A plan '{handle}' is being created.");
        }

        M.ProductResponse created;
        try
        {
            created = await _g.Write<M.ProductResponse, CreateProductError>(
                c => Client.Products.CreateProduct(new Req.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new M.CreateOrUpdateProductRequest
                    {
                        Product = new M.CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = $"{name.Trim()} ({brand.Brand})",
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = E.IntervalUnit.Month
                        }
                    }
                }, cancellationToken: c),
                async c => await ProductByHandleOrNullAsync(handle, c), ct);
        }
        catch (MaxioProblemException ex) when (!IsUnknownOutcome(ex))
        {
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw;
        }

        var product = created.Product ?? throw Problem(502, "The billing system did not return the plan.");
        await _claims.CompleteAsync(claim, "product:" + product.Id, ct);
        _logger.LogInformation("Created plan {Handle} as product {ProductId}", handle, product.Id);
        return ToPlan(product);
    }

    private async Task<M.ProductResponse?> ProductByHandleOrNullAsync(string handle, CancellationToken ct)
    {
        try
        {
            return await _g.Read(c => Client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c), ct);
        }
        catch (MaxioProblemException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureBrandFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = BRAND_FAMILY_PREFIX + brand.Id.ToString(CultureInfo.InvariantCulture);
        var found = await FamilyByHandleAsync(handle, ct);
        if (found != null)
        {
            return found.Value;
        }

        var claim = await _claims.TryClaimAsync($"family:{brand.Id}", "creating", ct);
        if (claim == null)
        {
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(500, ct);
                found = await FamilyByHandleAsync(handle, ct);
                if (found != null)
                {
                    return found.Value;
                }
            }

            var stale = await _claims.GetAsync($"family:{brand.Id}", ct);
            if (stale != null && DateTime.UtcNow - stale.CreatedUtc > ClaimStaleAfter)
            {
                claim = await _claims.TryTakeOverAsync(stale, "creating", ct);
            }

            if (claim == null)
            {
                throw Problem(409, "The brand's plan group is being set up. Try again in a moment.");
            }
        }

        try
        {
            var created = await _g.Write<M.ProductFamilyResponse, CreateProductFamilyError>(
                c => Client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new M.CreateProductFamilyRequest
                    {
                        ProductFamily = new M.CreateProductFamily { Name = brand.Brand, Handle = handle }
                    }
                }, cancellationToken: c),
                async c =>
                {
                    var id = await FamilyByHandleAsync(handle, c);
                    return id == null ? null : new M.ProductFamilyResponse { ProductFamily = new M.ProductFamily { Id = id } };
                }, ct);
            return created.ProductFamily?.Id ?? throw Problem(502, "The billing system did not return the product family.");
        }
        finally
        {
            await _claims.ReleaseAsync(claim, CancellationToken.None);
        }
    }

    private async Task<int?> FamilyByHandleAsync(string handle, CancellationToken ct)
    {
        var families = await _g.Read(c => Client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: c), ct);
        return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }

        var slug = Regex.Replace(sb.ToString(), "-+$", string.Empty);
        return slug.Length == 0 ? "plan" : slug;
    }

    // ------------------------------------------------------------------ admin: currency prices

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
        {
            throw Problem(422, "The currency must be a three-letter code such as EUR.");
        }

        if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price.Value)
        {
            throw Problem(422, "The price must be greater than zero, with at most two decimals.");
        }

        var iso = currency.Trim().ToUpperInvariant();

        var site = await _g.Read(c => Client.Sites.ReadSite(cancellationToken: c), ct);
        var allowed = site.Site.NonPrimaryCurrencies ?? [];
        if (!allowed.Contains(iso, StringComparer.OrdinalIgnoreCase))
        {
            throw Problem(422, allowed.Count == 0
                ? "The billing site has no additional currencies enabled."
                : "The currency is not enabled on the billing site. Enabled: " + string.Join(", ", allowed));
        }

        M.ProductResponse productResp;
        try
        {
            productResp = await _g.Read(c => Client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: c), ct);
        }
        catch (MaxioProblemException ex) when (ex.Status == 404)
        {
            throw Problem(404, "Plan not found.");
        }

        var product = productResp.Product ?? throw Problem(502, "The billing system did not return the plan.");
        if (product.ArchivedAt != null)
        {
            throw Problem(409, "The plan is archived.");
        }

        if ((product.TrialPriceInCents ?? 0) > 0 || (product.InitialChargeInCents ?? 0) > 0)
        {
            throw Problem(422, "Plans with a trial or an initial charge need a price for each of those too; they are not supported here.");
        }

        var pricePointId = product.DefaultProductPricePointId ?? throw Problem(409, "The plan has no default price point.");

        var existing = await CurrencyPricesAsync(planId, pricePointId, ct);
        if (existing.Any(p => p.Currency != null && p.Currency.Equals(iso, StringComparison.OrdinalIgnoreCase) && p.Role == E.CurrencyPriceRole.Baseline)
            is false)
        {
            // New currency: create it under a claim so a double submit does not create it twice.
            var claim = await _claims.TryClaimAsync($"currency:{pricePointId}:{iso}", "creating", ct);
            if (claim == null)
            {
                throw Problem(409, "A price in this currency is being set for the plan.");
            }

            try
            {
                await _g.Write<M.CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    c => Client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new M.CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices =
                            [
                                new M.CreateProductCurrencyPrice { Currency = iso, Price = Math.Max(1, decimal.ToInt32(decimal.Truncate(price.Value))), Role = E.CurrencyPriceRole.Baseline }
                            ]
                        }
                    }, cancellationToken: c),
                    async c =>
                    {
                        var now = await CurrencyPricesAsync(planId, pricePointId, c);
                        return now.Any(p => p.Currency == iso) ? new M.CurrencyPricesResponse { CurrencyPrices = now } : null;
                    }, ct);
            }
            finally
            {
                await _claims.ReleaseAsync(claim, CancellationToken.None);
            }

            existing = await CurrencyPricesAsync(planId, pricePointId, ct);
        }

        // Set the exact amount (also covers fractions the create call cannot carry).
        var row = existing.FirstOrDefault(p => p.Currency != null && p.Currency.Equals(iso, StringComparison.OrdinalIgnoreCase) && p.Role == E.CurrencyPriceRole.Baseline);
        if (row?.Id == null)
        {
            throw Problem(502, "The billing system did not store the currency price.");
        }

        if ((decimal?)row.Price != price)
        {
            await _g.Write<M.CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                c => Client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new M.UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new M.UpdateCurrencyPrice { Id = row.Id.Value, Price = (double)price.Value }]
                    }
                }, cancellationToken: c),
                async c =>
                {
                    var now = await CurrencyPricesAsync(planId, pricePointId, c);
                    return now.Any(p => p.Id == row.Id && (decimal?)p.Price == price) ? new M.CurrencyPricesResponse { CurrencyPrices = now } : null;
                }, ct);
        }

        var stored = (await CurrencyPricesAsync(planId, pricePointId, ct)).FirstOrDefault(p => p.Id == row.Id);
        if ((decimal?)stored?.Price != price)
        {
            throw Problem(502, "The billing system did not store the price as requested.");
        }

        _logger.LogInformation("Set {Currency} price on plan {PlanId}", iso, planId);
        return new CurrencyPriceDto(planId, iso, price.Value);
    }

    private async Task<IReadOnlyList<M.CurrencyPrice>> CurrencyPricesAsync(int productId, int pricePointId, CancellationToken ct)
    {
        var r = await _g.Read(c => Client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = A.ProductIdModel.Int(productId),
            PricePointId = A.PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true
        }, cancellationToken: c), ct);
        return r.PricePoint.CurrencyPrices ?? [];
    }

    // ------------------------------------------------------------------ admin: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? dateText, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw Problem(400, "The date is required and must look like YYYY-MM-DD.");
        }

        var sub = await ReadSubscriptionOrNullAsync(id, ct) ?? throw Problem(404, "Subscription not found.");
        if (!StateIn(sub, "active", "trialing"))
        {
            throw Problem(409, $"A subscription that is '{StateOf(sub)}' is not billed on a schedule; its next billing date cannot be set.");
        }

        var offset = (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
        // Noon in the site's own offset, so the date cannot slip a day.
        var when = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (when <= DateTimeOffset.UtcNow)
        {
            throw Problem(422, "The next billing date must be in the future.");
        }

        Func<M.Subscription, bool> reached = s => DateOnly.FromDateTime((s.NextAssessmentAt ?? s.CurrentPeriodEndsAt)?.DateTime ?? DateTime.MinValue) == day;
        var r = await _g.Write<M.SubscriptionResponse, UpdateSubscriptionError>(
            c => Client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { NextBillingAt = when } }
            }, cancellationToken: c), Reload(id, reached), ct);

        var after = await ReadSubscriptionOrNullAsync(id, ct) ?? r.Subscription ?? sub;
        if (!reached(after))
        {
            throw Problem(502, "The billing system did not apply the new billing date.");
        }

        _logger.LogInformation("Set next billing date of subscription {SubscriptionId} to {Date}", id, day);
        return await ToDtoAsync(after, ct);
    }
}
