using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing with Maxio as the system of record. Plan = Maxio product, brand = Maxio product family
/// (handle <c>brand-{CatalogBrand.Id}</c>), customer reference = the caller's JWT name.
/// </summary>
public class BillingService
{
    private const int MaxPages = 25;
    private const int PageSize = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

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

    private sealed class OutcomeUnknownException : Exception
    {
        public OutcomeUnknownException(Exception inner) : base("outcome unknown", inner) { }
    }

    // ---------------------------------------------------------------- plumbing

    private static string BrandHandle(int brandId) => $"brand-{brandId}";

    private static CancellationTokenSource Bound(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>Runs one SDK call, translating every SDK failure to a <see cref="BillingException"/>.</summary>
    private async Task<T> Call<T>(Func<Task<T>> call, string what, bool write = false)
    {
        var holder = BillingErrorCapture.Begin();
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                if (write) throw new OutcomeUnknownException(ex);
                throw new BillingException(502, $"Billing provider answered {what} with a response that could not be read.", ex);
            }
            throw Translate((int)ex.StatusCode, holder.Body, what, ex);
        }
        catch (ApiException ex)
        {
            throw Translate((int)ex.StatusCode, holder.Body, what, ex);
        }
        catch (SdkTimeoutException ex)
        {
            if (write) throw new OutcomeUnknownException(ex);
            throw new BillingException(504, $"Billing provider did not answer {what} in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            if (write) throw new OutcomeUnknownException(ex);
            throw new BillingException(502, $"Billing provider could not be reached for {what}.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applied");
            throw new BillingException(502, "Billing provider is unavailable.", ex);
        }
    }

    private BillingException Translate(int status, string? body, string what, Exception inner)
    {
        var reason = BillingErrorCapture.Describe(body);
        _logger.LogWarning("Maxio refused {What}: HTTP {Status}: {Reason}", what, status, reason);
        return status switch
        {
            404 => new BillingException(404, $"Not found at the billing provider ({what}): {reason}", inner),
            400 => new BillingException(400, $"The billing provider rejected the request ({what}): {reason}", inner),
            422 or 409 => new BillingException(409, $"The billing provider cannot do this ({what}): {reason}", inner),
            401 or 403 => new BillingException(502, "Billing provider is unavailable.", inner),
            429 => new BillingException(503, "Billing provider is busy, try again shortly.", inner),
            _ => new BillingException(502, $"Billing provider failed ({what}, HTTP {status}).", inner),
        };
    }

    private static bool IsNotFound(BillingException ex) => ex.StatusCode == 404;

    /// <summary>
    /// Runs a write. If its outcome is unknown (connection failure, unreadable 2xx), the provider is re-read and
    /// the outcome settled from what it holds; if that can not prove the write, the caller is told it is unknown.
    /// </summary>
    private async Task<T> Write<T>(Func<Task<T>> write, Func<Task<T?>> settle, string what) where T : class
    {
        try
        {
            return await Call(write, what, write: true);
        }
        catch (OutcomeUnknownException)
        {
            T? found = null;
            try { found = await settle(); } catch (BillingException) { }
            if (found != null) return found;
            throw new BillingException(503, $"The outcome of {what} could not be confirmed with the billing provider; check the subscription before retrying.");
        }
    }

    private async Task<bool> TryClaim(string key)
    {
        var claim = new BillingClaim { Key = key };
        try
        {
            _db.BillingClaims.Add(claim);
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task Release(string key)
    {
        try
        {
            var existing = await _db.BillingClaims.FindAsync(key);
            if (existing != null)
            {
                _db.BillingClaims.Remove(existing);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not release billing claim {Key}", key);
        }
    }

    /// <summary>claim, SDK work, release (the lock is deleted whether the work succeeds or not).</summary>
    private async Task<T> Locked<T>(string key, Func<Task<T>> work)
    {
        if (!await TryClaim(key))
            throw new BillingException(409, "Another billing operation is already in progress for this item.");
        try { return await work(); }
        finally { await Release(key); }
    }

    // ---------------------------------------------------------------- plans

    private static PlanDto ToPlan(Product p, int brandId, string? brandName) =>
        new(p.Id ?? 0, p.Handle ?? string.Empty, p.Name ?? string.Empty, p.PriceInCents ?? 0, (p.PriceInCents ?? 0) / 100m, brandId, brandName);

    /// <summary>The plans the shop offers: live products in the family of a catalog brand that need no card.</summary>
    public async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        using var cts = Bound(ct);
        var brands = await _brands.ListAsync(cts.Token);
        var plans = new List<PlanDto>();
        var truncated = false;
        foreach (var brand in brands)
        {
            for (var page = 1; ; page++)
            {
                IReadOnlyList<ProductResponse> products;
                try
                {
                    products = await Call(() => _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = "handle:" + BrandHandle(brand.Id),
                            Page = page,
                            PerPage = PageSize
                        }, cancellationToken: cts.Token), "listing plans");
                }
                catch (BillingException ex) when (IsNotFound(ex))
                {
                    break; // the brand has no plans yet
                }
                foreach (var pr in products)
                {
                    var p = pr.Product;
                    if (p?.Id == null || p.ArchivedAt != null || p.RequireCreditCard == true) continue;
                    plans.Add(ToPlan(p, brand.Id, brand.Brand));
                }
                if (products.Count < PageSize) break;
                if (page >= MaxPages) { truncated = true; break; }
            }
        }
        return (plans, truncated);
    }

    private async Task<PlanDto> RequireOfferedPlan(string? handle, CancellationToken ct, string field = "planHandle")
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, $"{field} is required.");
        var (plans, _) = await OfferedPlans(ct);
        return plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal))
            ?? throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ---------------------------------------------------------------- subscription reads

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        try
        {
            var r = await Call(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), "reading the subscription");
            return r.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
        }
        catch (BillingException ex) when (IsNotFound(ex))
        {
            throw new BillingException(404, $"Subscription {id} was not found.");
        }
    }

    private async Task<Subscription> ReadOwned(int id, string caller, CancellationToken ct)
    {
        var sub = await ReadSub(id, ct);
        if (!string.Equals(sub.Customer?.Reference, caller, StringComparison.Ordinal))
            throw new BillingException(404, $"Subscription {id} was not found."); // do not reveal other shoppers' subscriptions
        return sub;
    }

    private static bool Is(Subscription s, params SubscriptionState[] states) =>
        s.State != null && states.Any(x => s.State == x);

    private static bool Live(Subscription s) => Is(s, SubscriptionState.Active, SubscriptionState.Trialing);

    private async Task<SubscriptionDto> ToDto(Subscription sub, CancellationToken ct)
    {
        var balance = sub.BalanceInCents;
        var owes = balance == null || balance > 0;
        var complete = true;
        if (!owes && sub.Id != null)
        {
            // balance_in_cents is one source; open invoices with an amount due are the second.
            for (var page = 1; ; page++)
            {
                var r = await Call(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: ct), "listing open invoices");
                var invoices = r.Invoices ?? new List<Invoice>();
                if (invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0))
                {
                    owes = true;
                    break;
                }
                if (invoices.Count < PageSize) break;
                if (page >= MaxPages) { complete = false; owes = true; break; }
            }
        }
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.Value ?? "unknown", sub.Product?.Handle, sub.Product?.Name,
            !owes, complete, balance, sub.NextAssessmentAt, sub.CurrentPeriodEndsAt, sub.CanceledAt, sub.OnHoldAt);
    }

    public async Task<SubscriptionDto> GetSubscription(int id, string caller, CancellationToken ct)
    {
        using var cts = Bound(ct);
        var sub = await ReadOwned(id, caller, cts.Token);
        return await ToDto(sub, cts.Token);
    }

    // ---------------------------------------------------------------- subscribe

    private async Task<int> EnsureCustomer(string caller, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            try
            {
                var r = await Call(() => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = caller }, cancellationToken: ct), "finding the customer");
                return r.Customer?.Id;
            }
            catch (BillingException ex) when (IsNotFound(ex))
            {
                return null;
            }
        }

        var existing = await Find();
        if (existing != null) return existing.Value;

        var user = await _users.FindByNameAsync(caller);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(400, "Your account has no email address, which billing needs to create your customer record.");

        return await Locked("op|customer|" + caller, async () =>
        {
            var again = await Find();
            if (again != null) return again.Value;
            var created = await Write(
                async () => (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = caller,
                            LastName = caller,
                            Email = email,
                            Reference = caller
                        }
                    }
                }, cancellationToken: ct)).Customer,
                async () => (await Find()) is { } id ? new Customer { Id = id } : null,
                "creating the customer");
            return created?.Id ?? throw new BillingException(502, "Billing provider returned no customer.");
        });
    }

    public async Task<SubscriptionDto> Subscribe(string caller, string? planHandle, CancellationToken ct)
    {
        using var cts = Bound(ct);
        var plan = await RequireOfferedPlan(planHandle, cts.Token);

        var site = await Call(() => _client.Sites.ReadSite(cancellationToken: cts.Token), "reading the site");
        var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var customerId = await EnsureCustomer(caller, cts.Token);

        var held = await Call(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cts.Token), "listing your subscriptions");
        var same = held.Select(h => h.Subscription).FirstOrDefault(s => s?.Product?.Handle == plan.Handle);
        if (same != null)
            throw new BillingException(409, $"You already hold plan '{plan.Handle}' (subscription {same.Id}); restart it or switch it instead.");

        var claimKey = $"sub|{caller}|{plan.Handle}";
        if (!await TryClaim(claimKey))
            throw new BillingException(409, $"You already hold plan '{plan.Handle}' or are subscribing to it right now.");

        var reference = $"{caller}|{plan.Handle}";
        try
        {
            var sub = await Write(
                async () => (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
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
                }, cancellationToken: cts.Token)).Subscription,
                async () =>
                {
                    try
                    {
                        return (await _client.Subscriptions.FindSubscription(
                            new FindSubscriptionRequest { Reference = reference }, cancellationToken: cts.Token)).Subscription;
                    }
                    catch (ApiException)
                    {
                        return null;
                    }
                },
                "creating the subscription");
            if (sub?.Id == null) throw new BillingException(502, "Billing provider returned no subscription.");
            _logger.LogInformation("{Caller} subscribed to {Plan}: subscription {Id} is {State}", caller, plan.Handle, sub.Id, sub.State);
            return await ToDto(sub, cts.Token);
        }
        catch
        {
            await Release(claimKey); // the provider did not take the subscription: free the claim
            throw;
        }
    }

    // ---------------------------------------------------------------- pause / resume / cancel / restart

    private async Task<T> Transition<T>(int id, string caller, Func<Subscription, CancellationToken, Task<T>> body, CancellationToken ct)
    {
        using var cts = Bound(ct);
        var sub = await ReadOwned(id, caller, cts.Token);
        return await Locked("op|" + id, () => body(sub, cts.Token));
    }

    private async Task<SubscriptionDto> Settled(Func<Task<Subscription?>> write, int id, Func<Subscription, bool> achieved, string what, CancellationToken ct)
    {
        var result = await Write<Subscription>(
            async () => await write() ?? throw new BillingException(502, "Billing provider returned no subscription."),
            async () =>
            {
                var s = await ReadSub(id, ct);
                return achieved(s) ? s : null;
            }, what);
        // the read-back proves the end state, not the 2xx
        var current = await ReadSub(id, ct);
        if (!achieved(current))
            throw new BillingException(409, $"The billing provider accepted {what} but the subscription is '{current.State}'.");
        return await ToDto(current, ct);
    }

    public Task<SubscriptionDto> Pause(int id, string caller, CancellationToken ct) =>
        Transition(id, caller, async (sub, t) =>
        {
            if (Is(sub, SubscriptionState.OnHold)) throw new BillingException(409, "The subscription is already paused.");
            if (Is(sub, SubscriptionState.Canceled)) throw new BillingException(409, "The subscription is cancelled; restart it first.");
            if (!Live(sub)) throw new BillingException(409, $"A subscription that is '{sub.State}' cannot be paused.");
            return await Settled(async () => (await _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription,
                id, s => Is(s, SubscriptionState.OnHold), "pausing the subscription", t);
        }, ct);

    public Task<SubscriptionDto> Resume(int id, string caller, CancellationToken ct) =>
        Transition(id, caller, async (sub, t) =>
        {
            if (Is(sub, SubscriptionState.Canceled)) throw new BillingException(409, "The subscription is cancelled; use restart.");
            if (Live(sub)) throw new BillingException(409, "The subscription is not paused.");
            if (!Is(sub, SubscriptionState.OnHold)) throw new BillingException(409, $"A subscription that is '{sub.State}' cannot be resumed.");
            return await Settled(async () => (await _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription,
                id, Live, "resuming the subscription", t);
        }, ct);

    public Task<SubscriptionDto> Cancel(int id, string caller, CancellationToken ct) =>
        Transition(id, caller, async (sub, t) =>
        {
            if (Is(sub, SubscriptionState.Canceled)) throw new BillingException(409, "The subscription is already cancelled.");
            if (Is(sub, SubscriptionState.Expired, SubscriptionState.FailedToCreate))
                throw new BillingException(409, $"A subscription that is '{sub.State}' cannot be cancelled.");
            return await Settled(async () => (await _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new CancellationRequest { Subscription = new CancellationOptions() }
                }, cancellationToken: t)).Subscription,
                id, s => Is(s, SubscriptionState.Canceled), "cancelling the subscription", t);
        }, ct);

    private Task<Subscription?> Reactivate(int id, CancellationToken t) =>
        Task.Run(async () => (await _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, IncludeTrial = false }
            }, cancellationToken: t)).Subscription, t);

    public Task<SubscriptionDto> Restart(int id, string caller, CancellationToken ct) =>
        Transition(id, caller, async (sub, t) =>
        {
            if (Is(sub, SubscriptionState.OnHold)) throw new BillingException(409, "The subscription is paused, not cancelled; resume it.");
            if (!Is(sub, SubscriptionState.Canceled)) throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is '{sub.State}'.");
            return await Settled(() => Reactivate(id, t), id, Live, "restarting the subscription", t);
        }, ct);

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> Switch(int id, string caller, string? planHandle, CancellationToken ct) =>
        Transition(id, caller, async (sub, t) =>
        {
            var plan = await RequireOfferedPlan(planHandle, t);
            if (sub.Product?.Handle == plan.Handle) throw new BillingException(409, "The subscription is already on this plan.");

            Task<Subscription?> Migrate() => Task.Run(async () => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = false }
                    }
                }, cancellationToken: t)).Subscription, t);

            Task<Subscription?> ChangeInPlace() => Task.Run(async () => (await _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                }, cancellationToken: t)).Subscription, t);

            bool OnPlanAndLive(Subscription s) => s.Product?.Handle == plan.Handle && Live(s);

            if (Live(sub))
                return await Settled(Migrate, id, OnPlanAndLive, "switching the plan", t);

            if (Is(sub, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
            {
                // restart first (migration only accepts a live subscription), then switch
                await Settled(() => Reactivate(id, t), id, Live, "restarting the subscription before switching", t);
                return await Settled(Migrate, id, OnPlanAndLive, "switching the plan", t);
            }

            if (Is(sub, SubscriptionState.OnHold))
            {
                await Settled(async () => (await _client.SubscriptionStatus.ResumeSubscription(
                    new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription,
                    id, Live, "resuming the subscription before switching", t);
                return await Settled(Migrate, id, OnPlanAndLive, "switching the plan", t);
            }

            if (Is(sub, SubscriptionState.PastDue, SubscriptionState.SoftFailure, SubscriptionState.Suspended,
                    SubscriptionState.AwaitingSignup, SubscriptionState.Pending))
                return await Settled(ChangeInPlace, id, s => s.Product?.Handle == plan.Handle, "switching the plan", t);

            throw new BillingException(409, $"A subscription that is '{sub.State}' cannot be switched to another plan.");
        }, ct);

    // ---------------------------------------------------------------- usage

    public async Task<UsageResponse> UsageForDay(int id, string caller, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required as YYYY-MM-DD.");

        using var cts = Bound(ct);
        var t = cts.Token;
        var sub = await ReadOwned(id, caller, t);
        var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var until = since.AddDays(1);

        var comps = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), "listing the subscription's components");

        var entries = new List<UsageEntryDto>();
        var truncated = false;
        foreach (var c in comps.Select(x => x.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt == null))
        {
            for (var page = 1; ; page++)
            {
                var usages = await Call(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: t), "listing usage");
                foreach (var u in usages.Select(x => x.Usage).Where(u => u != null))
                {
                    var at = u!.CreatedAt;
                    // until is inclusive of midnight: keep only the requested calendar day
                    if (at == null || DateOnly.FromDateTime(at.Value.ToOffset(offset).DateTime) != day) continue;
                    string? qty = u.Quantity == null ? null
                        : u.Quantity.TryGetInt(out var qi) ? qi.ToString(CultureInfo.InvariantCulture)
                        : u.Quantity.TryGetString(out var qs) ? qs : null;
                    entries.Add(new UsageEntryDto(u.Id, c.ComponentId, c.ComponentHandle, c.Name, qty, at, u.Memo));
                }
                if (usages.Count < PageSize) break;
                if (page >= MaxPages) { truncated = true; break; }
            }
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), entries, truncated);
    }

    // ---------------------------------------------------------------- staff: plans

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? string.Empty : "plan-" + s;
    }

    public async Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is null or <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        if (decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice.Value)
            throw new BillingException(400, "monthlyPrice can have at most two decimals.");
        var handle = Slug(request.Name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        using var cts = Bound(ct);
        var t = cts.Token;

        // the brand must be one in the shop's catalog
        var brands = await _brands.ListAsync(t);
        var brand = request.BrandId != null
            ? brands.FirstOrDefault(b => b.Id == request.BrandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null)
            throw new BillingException(400, "brand must be one of the catalog's brands (brandId or brand name).");

        // handle already used at the provider?
        try
        {
            await Call(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), "checking the plan handle");
            throw new BillingException(409, $"A plan named '{request.Name}' already exists.");
        }
        catch (BillingException ex) when (IsNotFound(ex)) { }

        var claimKey = "plan|" + handle;
        if (!await TryClaim(claimKey))
            throw new BillingException(409, $"A plan named '{request.Name}' already exists or is being created.");

        try
        {
            await EnsureFamily(brand, t);
            var cents = (long)(request.MonthlyPrice.Value * 100m);
            var product = await Write(
                async () => (await _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = "handle:" + BrandHandle(brand.Id),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = request.Name.Trim(),
                            Description = request.Name.Trim(),
                            Handle = handle,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false
                        }
                    }
                }, cancellationToken: t)).Product,
                async () =>
                {
                    try { return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t)).Product; }
                    catch (ApiException) { return null; }
                }, "creating the plan");
            if (product?.Id == null) throw new BillingException(502, "Billing provider returned no plan.");
            _logger.LogInformation("Plan {Handle} created as product {Id} under brand {Brand}", handle, product.Id, brand.Id);
            return ToPlan(product, brand.Id, brand.Brand);
        }
        catch
        {
            await Release(claimKey);
            throw;
        }
    }

    private async Task EnsureFamily(CatalogBrand brand, CancellationToken t)
    {
        var handle = BrandHandle(brand.Id);
        async Task<bool> Exists()
        {
            var families = await Call(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), "listing brand families");
            return families.Any(f => f.ProductFamily?.Handle == handle && f.ProductFamily.ArchivedAt == null);
        }
        if (await Exists()) return;
        try
        {
            await Write<ProductFamily>(
                async () => (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle }
                    }
                }, cancellationToken: t)).ProductFamily!,
                async () => await Exists() ? new ProductFamily() : null, "creating the brand family");
        }
        catch (BillingException)
        {
            if (!await Exists()) throw; // otherwise created concurrently
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || !Regex.IsMatch(currency, "^[A-Z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter code.");
        if (request.Price is null or <= 0) throw new BillingException(400, "price must be greater than zero.");

        using var cts = Bound(ct);
        var t = cts.Token;

        var (plans, _) = await OfferedPlans(t);
        if (plans.All(p => p.Id != planId)) throw new BillingException(404, $"Plan {planId} was not found.");

        var product = (await Call(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t), "reading the plan")).Product;
        var pricePointId = product?.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");

        async Task<ProductPricePoint?> ReadPoint() =>
            (await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true
            }, cancellationToken: t), "reading the price point")).PricePoint;

        return await Locked($"op|plan|{planId}|{currency}", async () =>
        {
            var point = await ReadPoint();
            var existing = point?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            var price = request.Price.Value;

            async Task<ProductPricePoint?> Settle() =>
                (await ReadPoint()) is { } p && p.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && (decimal?)c.Price == price) == true ? p : null;

            if (existing?.Id != null)
            {
                await Write(async () => await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price } }
                    }
                }, cancellationToken: t),
                async () => await Settle() is { } ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null,
                "updating the currency price");
            }
            else
            {
                if (decimal.Truncate(price) != price)
                    throw new BillingException(400, "A new currency price must be a whole number of currency units.");
                await Write(async () => await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline } }
                    }
                }, cancellationToken: t),
                async () => await Settle() is { } ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null,
                "creating the currency price");
            }

            // read back from the provider: the plan is priced in that currency at that value
            var proof = await Settle();
            if (proof == null)
                throw new BillingException(502, "The billing provider accepted the price but does not show it on the plan.");
            return new CurrencyPriceDto(planId, currency, price);
        });
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required as YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "The next billing date must be in the future.");

        using var cts = Bound(ct);
        var t = cts.Token;
        var sub = await ReadSub(id, t);
        if (!Live(sub))
            throw new BillingException(409, $"A subscription that is '{sub.State}' is not billed on a schedule, so it cannot be given a billing date; resume or restart it first.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        bool Achieved(Subscription s) =>
            Live(s) && s.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(s.CurrentPeriodEndsAt.Value.ToOffset(offset).DateTime) == day;

        return await Locked("op|" + id, () => Settled(async () => (await _client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: t)).Subscription,
            id, Achieved, "setting the next billing date", t));
    }
}
