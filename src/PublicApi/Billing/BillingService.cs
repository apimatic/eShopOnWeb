using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the billing system of record). Public methods take the request's
/// cancellation token and run under one 90 s budget.
/// </summary>
public partial class BillingService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 25;
    private const int MaxInvoicePages = 25;
    private const int MaxUsagePages = 50;
    private const int MaxPricePointPages = 10;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(3);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly MaxioCaller _caller;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient maxio, MaxioCaller caller, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _caller = caller;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<PlansResponse> ListPlans(CancellationToken requestAborted)
    {
        using var budget = MaxioCaller.StartBudget(requestAborted);
        var (products, truncated) = await ListOfferedProducts(null, budget.Token);
        var brands = await BrandNames(budget.Token);
        return new PlansResponse(products.Select(p => ToPlan(p, brands)).ToList(), truncated);
    }

    private async Task<(List<Product> Products, bool Truncated)> ListOfferedProducts(string? stopAtHandle, CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await _caller.Call("ListProducts", () => _maxio.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct));
            foreach (var pr in batch)
            {
                var p = pr.Product;
                if (p.ArchivedAt != null) continue;
                all.Add(p);
                if (stopAtHandle != null && string.Equals(p.Handle, stopAtHandle, StringComparison.Ordinal))
                    return (all, false);
            }
            if (batch.Count < PageSize) return (all, false);
        }
        return (all, true);
    }

    /// <summary>The plan handle must be one that GET /api/plans offers, not just a product that exists.</summary>
    private async Task<Product> RequireOffered(string handle, CancellationToken ct)
    {
        var (products, truncated) = await ListOfferedProducts(handle, ct);
        var found = products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (found != null) return found;
        if (truncated) throw new BillingException(422, "Cannot confirm that this plan is offered.");
        throw new BillingException(404, $"Plan '{handle}' is not offered.");
    }

    private async Task<Dictionary<int, string>> BrandNames(CancellationToken ct) =>
        await _db.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, ct);

    private static PlanDto ToPlan(Product p, Dictionary<int, string> brands)
    {
        BrandDto? brand = null;
        var fh = p.ProductFamily?.Handle;
        if (fh != null && fh.StartsWith("brand-", StringComparison.Ordinal) &&
            int.TryParse(fh.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
            brands.TryGetValue(id, out var name))
            brand = new BrandDto(id, name);
        return new PlanDto(p.Id ?? 0, p.Handle ?? string.Empty, p.Name ?? string.Empty, p.PriceInCents ?? 0, brand);
    }

    // ------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> Subscribe(string userName, string planHandle, CancellationToken requestAborted)
    {
        using var budget = MaxioCaller.StartBudget(requestAborted);
        var ct = budget.Token;
        var plan = await RequireOffered(planHandle, ct);
        var customerId = await ResolveCustomer(userName, ct);

        // A live subscription to the same plan is refused; other plans are unrestricted.
        var existing = await _caller.Call("ListCustomerSubscriptions", () => _maxio.Customers.ListCustomerSubscriptions(
            new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        var dup = existing.Select(e => e.Subscription).FirstOrDefault(s =>
            s != null && s.State != SubscriptionState.Canceled &&
            string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal));
        if (dup != null)
            throw new BillingException(409, $"You already hold subscription {dup.Id} to this plan; restart or switch it instead.");

        var claimKey = $"sub:{userName}:{plan.Handle}";
        if (!await TryClaim(claimKey))
            throw new BillingException(409, "A subscribe to this plan is already in progress for you.");
        try
        {
            var site = await _caller.Call("ReadSite", () => _maxio.Sites.ReadSite(cancellationToken: ct));
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var reference = Guid.NewGuid().ToString("N");
            Subscription sub;
            try
            {
                var created = await _caller.Run("CreateSubscription",
                    () => _maxio.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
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
                    }, cancellationToken: ct),
                    (CreateSubscriptionError e) => MaxioCaller.Reason(e, e.TryGetErrorListResponse1(out var l) ? l : null));
                sub = created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
            }
            catch (UnknownOutcomeException ex)
            {
                // Settle the outcome: find the subscription by the reference we sent.
                _logger.LogWarning("CreateSubscription outcome unknown for {Reference}; re-reading", reference);
                sub = await FindByReference(reference, ct)
                      ?? throw new BillingException(502, "The subscription was not created (outcome checked with the billing provider).", null, ex);
            }
            return await ToSubscriptionDto(sub, ct);
        }
        finally
        {
            await ReleaseClaim(claimKey);
        }
    }

    private async Task<Subscription?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            var found = await _caller.Run("FindSubscription",
                () => _maxio.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct),
                (FindSubscriptionError e) => MaxioCaller.Reason(e, null));
            return found.Subscription;
        }
        catch (BillingException e) when (e is UnknownOutcomeException || e.MaxioStatus == 404)
        {
            return null;
        }
    }

    private async Task<int> ResolveCustomer(string userName, CancellationToken ct)
    {
        var existing = await TryReadCustomer(userName, ct);
        if (existing != null) return existing.Value;

        // Remedy: the Maxio customer does not exist yet; create it (claim guards concurrent creates).
        var claimKey = $"cust:{userName}";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (!await TryClaim(claimKey))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                var made = await TryReadCustomer(userName, ct);
                if (made != null) return made.Value;
                continue;
            }
            try
            {
                var user = await _users.FindByNameAsync(userName);
                var email = user?.Email ?? userName;
                var local = email.Split('@')[0];
                try
                {
                    var created = await _caller.Run("CreateCustomer",
                        () => _maxio.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer
                                {
                                    FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                                    LastName = "Shopper",
                                    Email = email,
                                    Reference = userName
                                }
                            }
                        }, cancellationToken: ct),
                        (CreateCustomerError e) => MaxioCaller.Reason(e, null));
                    return created.Customer.Id ?? throw new BillingException(502, "Maxio returned no customer id.");
                }
                catch (BillingException ex) when (ex is UnknownOutcomeException || ex.MaxioStatus == 422)
                {
                    // Created by a concurrent request, or the outcome is unknown: re-read by the reference we sent.
                    var found = await TryReadCustomer(userName, ct);
                    if (found != null) return found.Value;
                    throw;
                }
            }
            finally
            {
                await ReleaseClaim(claimKey);
            }
        }
        throw new BillingException(409, "Your billing profile is being created; try again shortly.");
    }

    private async Task<int?> TryReadCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _caller.Call("ReadCustomerByReference", () => _maxio.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
            return r.Customer.Id;
        }
        catch (BillingException e) when (e is not UnknownOutcomeException && e.MaxioStatus == 404)
        {
            return null;
        }
    }

    // --------------------------------------------------- subscription page

    public async Task<SubscriptionDto> GetSubscription(string userName, int id, CancellationToken requestAborted)
    {
        using var budget = MaxioCaller.StartBudget(requestAborted);
        var sub = await GetOwned(userName, id, budget.Token);
        return await ToSubscriptionDto(sub, budget.Token);
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await _caller.Call("ReadSubscription", () => _maxio.Subscriptions.ReadSubscription(
            new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    /// <summary>Reads the subscription and requires it to belong to the caller; others get 404.</summary>
    private async Task<Subscription> GetOwned(string userName, int id, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSub(id, ct); }
        catch (BillingException e) when (e is not UnknownOutcomeException && e.MaxioStatus == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, userName, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<SubscriptionDto> ToSubscriptionDto(Subscription sub, CancellationToken ct)
    {
        var paid = await IsPaid(sub, ct);
        return new SubscriptionDto(sub.Id ?? 0, sub.Product?.Handle, sub.Product?.Name,
            sub.State?.Value ?? "unknown", paid, sub.BalanceInCents ?? 0, sub.NextAssessmentAt);
    }

    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if ((sub.BalanceInCents ?? 0) > 0) return false;
        if (sub.State == SubscriptionState.PastDue || sub.State == SubscriptionState.Unpaid ||
            sub.State == SubscriptionState.SoftFailure) return false;
        for (var page = 1; page <= MaxInvoicePages; page++)
        {
            var r = await _caller.Call("ListInvoices", () => _maxio.Invoices.ListInvoices(
                new Req.Invoices.ListInvoicesRequest { SubscriptionId = sub.Id, Page = page, PerPage = PageSize }, cancellationToken: ct));
            foreach (var inv in r.Invoices)
            {
                if (inv.Status == InvoiceStatus.Voided || inv.Status == InvoiceStatus.Canceled ||
                    inv.Status == InvoiceStatus.Draft || inv.Status == InvoiceStatus.Paid) continue;
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (r.Invoices.Count < PageSize) return true;
        }
        throw new BillingException(422, "Cannot determine whether money is owed on this subscription.");
    }

    // ----------------------------------------- pause / resume / cancel / restart

    public Task<SubscriptionDto> Pause(string userName, int id, CancellationToken ra) =>
        StateChange(userName, id, ra, "PauseSubscription",
            ct => _caller.Run("PauseSubscription",
                () => _maxio.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                (PauseSubscriptionError e) => MaxioCaller.Reason(e, e.TryGetErrorListResponse1(out var l) ? l : null)),
            s => s.State == SubscriptionState.OnHold);

    public Task<SubscriptionDto> Resume(string userName, int id, CancellationToken ra) =>
        StateChange(userName, id, ra, "ResumeSubscription", ct => ResumeCall(id, ct),
            s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing);

    private Task<SubscriptionResponse> ResumeCall(int id, CancellationToken ct) =>
        _caller.Run("ResumeSubscription",
            () => _maxio.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            (ResumeSubscriptionError e) => MaxioCaller.Reason(e, e.TryGetErrorListResponse1(out var l) ? l : null));

    public Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken ra) =>
        StateChange(userName, id, ra, "CancelSubscription",
            ct => _caller.Run("CancelSubscription",
                () => _maxio.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                (CancelSubscriptionError e) => MaxioCaller.Reason(e, null)),
            s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> Restart(string userName, int id, CancellationToken ra) =>
        StateChange(userName, id, ra, "ReactivateSubscription", ct => ReactivateCall(id, true, ct),
            s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing);

    private Task<SubscriptionResponse> ReactivateCall(int id, bool resume, CancellationToken ct) =>
        _caller.Run("ReactivateSubscription",
            () => _maxio.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest
                {
                    PreserveBalance = true,
                    Resume = resume ? MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) : null
                }
            }, cancellationToken: ct),
            (ReactivateSubscriptionError e) => MaxioCaller.Reason(e, e.TryGetErrorListResponse1(out var l) ? l : null));

    /// <summary>
    /// Owner check, then the write. REMEDY: a 4xx refusal when the subscription is already in the asked state
    /// is answered with what a re-read finds; an unknown outcome is settled by the same re-read.
    /// </summary>
    private async Task<SubscriptionDto> StateChange(string userName, int id, CancellationToken requestAborted, string op,
        Func<CancellationToken, Task<SubscriptionResponse>> write, Func<Subscription, bool> isDone)
    {
        using var budget = MaxioCaller.StartBudget(requestAborted);
        var ct = budget.Token;
        await GetOwned(userName, id, ct);
        Subscription result;
        try
        {
            var r = await write(ct);
            result = r.Subscription ?? await ReadSub(id, ct);
        }
        catch (UnknownOutcomeException ex)
        {
            _logger.LogWarning("{Op} outcome unknown for subscription {Id}; re-reading", op, id);
            var now = await ReadSubOrNull(id, ct);
            if (now == null || !isDone(now))
                throw new BillingException(502, "The change was not applied (outcome checked with the billing provider).", null, ex);
            result = now;
        }
        catch (BillingException ex) when (ex is not UnknownOutcomeException && ex.MaxioStatus is >= 400 and < 500 && ex.MaxioStatus != 404)
        {
            var now = await ReadSubOrNull(id, ct);
            if (now == null || !isDone(now)) throw;
            result = now;
        }
        return await ToSubscriptionDto(result, ct);
    }

    private async Task<Subscription?> ReadSubOrNull(int id, CancellationToken ct)
    {
        try { return await ReadSub(id, ct); }
        catch (BillingException) { return null; }
    }

    // ----------------------------------------------------------------- switch

    public async Task<SubscriptionDto> Switch(string userName, int id, string planHandle, CancellationToken requestAborted)
    {
        using var budget = MaxioCaller.StartBudget(requestAborted);
        var ct = budget.Token;
        var plan = await RequireOffered(planHandle, ct);
        await GetOwned(userName, id, ct);
        bool OnPlan(Subscription s) => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal);
        bool Live(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

        Subscription result;
        try
        {
            result = await MigrateCall(id, plan.Handle!, ct);
        }
        catch (UnknownOutcomeException ex)
        {
            var now = await ReadSubOrNull(id, ct);
            if (now == null || !OnPlan(now))
                throw new BillingException(502, "The switch was not applied (outcome checked with the billing provider).", null, ex);
            result = now;
        }
        catch (BillingException ex) when (ex is not UnknownOutcomeException && ex.MaxioStatus is >= 400 and < 500 && ex.MaxioStatus != 404)
        {
            var now = await ReadSubOrNull(id, ct) ?? throw ex;
            if (OnPlan(now) && Live(now))
            {
                result = now; // already switched (repeat of the same request)
            }
            else if (now.State == SubscriptionState.Canceled || now.State == SubscriptionState.Unpaid ||
                     now.State == SubscriptionState.TrialEnded)
            {
                // Put the subscription on the new plan, then bring it back to active.
                if (!OnPlan(now))
                    await UpdateProduct(id, plan.Handle!, ct);
                await ReactivateCall(id, false, ct);
                result = await ReadSub(id, ct);
            }
            else if (now.State == SubscriptionState.OnHold)
            {
                await ResumeCall(id, ct);
                result = await MigrateCall(id, plan.Handle!, ct);
            }
            else throw;
        }
        return await ToSubscriptionDto(result, ct);
    }

    private async Task<Subscription> MigrateCall(int id, string handle, CancellationToken ct)
    {
        var r = await _caller.Run("MigrateSubscriptionProduct",
            () => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true }
                }
            }, cancellationToken: ct),
            (MigrateSubscriptionProductError e) => MaxioCaller.Reason(e, e.TryGetErrorListResponse1(out var l) ? l : null));
        return r.Subscription ?? await ReadSub(id, ct);
    }

    private Task<SubscriptionResponse> UpdateProduct(int id, string handle, CancellationToken ct) =>
        _caller.Run("UpdateSubscription",
            () => _maxio.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
            }, cancellationToken: ct),
            (UpdateSubscriptionError e) => MaxioCaller.Reason(e, e.TryGetErrorListResponse1(out var l) ? l : null));

    // ------------------------------------------------------------------ usage

    public async Task<UsageResponse> GetUsage(string userName, int id, string? date, CancellationToken requestAborted)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "Query parameter 'date' is required and must be YYYY-MM-DD.");
        using var budget = MaxioCaller.StartBudget(requestAborted);
        var ct = budget.Token;
        await GetOwned(userName, id, ct);

        var comps = await _caller.Call("ListSubscriptionComponents", () => _maxio.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component)
            .Where(c => c?.Kind == ComponentKind.MeteredComponent && c.ComponentId != null).ToList();

        var since = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero);
        var until = since.AddDays(1);
        var results = new List<ComponentUsageDto>();
        var anyTruncated = false;
        foreach (var c in metered)
        {
            var entries = new List<UsageEntryDto>();
            var truncated = true;
            for (var page = 1; page <= MaxUsagePages; page++)
            {
                var batch = await _caller.Call("ListUsages", () => _maxio.SubscriptionComponents.ListUsages(
                    new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize
                    }, cancellationToken: ct));
                foreach (var ur in batch)
                {
                    var u = ur.Usage;
                    // Keep only usage recorded on the picked day (the upper bound includes next midnight).
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.Id, QuantityOf(u.Quantity), u.CreatedAt, u.Memo));
                }
                if (batch.Count < PageSize) { truncated = false; break; }
            }
            anyTruncated |= truncated;
            results.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.ComponentHandle, c.Name, c.UnitName,
                entries.Sum(e => e.Quantity), truncated, entries));
        }
        return new UsageResponse(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), results, anyTruncated);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ claims

    private async Task<bool> TryClaim(string key)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                _db.BillingClaims.Add(new BillingClaim { ClaimKey = key, CreatedUtc = DateTime.UtcNow });
                await _db.SaveChangesAsync();
                return true;
            }
            catch (DbUpdateException)
            {
                // The store refused the second claim for this key.
                _db.ChangeTracker.Clear();
                var old = await _db.BillingClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
                if (old == null || old.CreatedUtc > DateTime.UtcNow - StaleClaim) return false;
                try
                {
                    _db.BillingClaims.Remove(old);
                    await _db.SaveChangesAsync();
                }
                catch (DbUpdateException) { _db.ChangeTracker.Clear(); return false; }
            }
        }
        return false;
    }

    private async Task ReleaseClaim(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.BillingClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
            if (row != null)
            {
                _db.BillingClaims.Remove(row);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release billing claim {Key}; it expires on its own", key);
        }
    }
}
