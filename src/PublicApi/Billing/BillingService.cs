using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using M = MaxioAdvancedBilling.Models;
using E = MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Models.AnyOf;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Shopper-facing billing flows. Maxio is the system of record; nothing here is stubbed.</summary>
public class BillingService
{
    internal const int PAGE_SIZE = 200;
    internal const int MAX_PAGES = 50;
    private const string LAST_NAME = "Shopper"; // no JWT claim carries a surname; Maxio requires one

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioCaller _maxio;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IRepository<BillingClaim> _claims;
    private readonly IAppLogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, MaxioCaller maxio, UserManager<ApplicationUser> users,
        IRepository<BillingClaim> claims, IAppLogger<BillingService> logger)
    {
        _client = client;
        _maxio = maxio;
        _users = users;
        _claims = claims;
        _logger = logger;
    }

    // ---------- plans ----------

    public Task<PlansResponse> ListPlansAsync(CancellationToken ct)
        => _maxio.Bounded(ct, async token =>
        {
            var (plans, complete) = await WalkPlansAsync(token);
            return new PlansResponse(plans, complete);
        });

    /// <summary>Walks ListProducts. The list this returns is what "plans a shopper can subscribe to" means.</summary>
    internal Task<(List<PlanDto> Plans, bool Complete)> WalkPlansAsync(CancellationToken ct)
        => WalkPlansAsync(_client, _maxio, ct);

    internal static async Task<(List<PlanDto> Plans, bool Complete)> WalkPlansAsync(
        MaxioAdvancedBillingClient client, MaxioCaller maxio, CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await maxio.Read<IReadOnlyList<M.ProductResponse>, RawError>("ListProducts",
                () => client.Products.ListProducts(new MaxioAdvancedBilling.Requests.Products.ListProductsRequest
                { Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct));
            foreach (var p in batch.Select(b => b.Product).Where(p => p != null))
            {
                var plan = ToPlan(p!);
                if (plan != null && p!.ArchivedAt == null) plans.Add(plan);
            }
            if (batch.Count < PAGE_SIZE) return (plans, true);
        }
        return (plans, false);
    }

    internal static PlanDto? ToPlan(M.Product p)
    {
        if (p.Id == null || string.IsNullOrWhiteSpace(p.Handle)) return null;
        var cents = p.PriceInCents ?? 0;
        return new PlanDto(p.Id.Value, p.Name ?? p.Handle, p.Handle, cents / 100m, cents, p.Interval,
            p.IntervalUnit?.Value, p.ProductFamily?.Name);
    }

    /// <summary>Cross-operation invariant: a handle must be one the plans list offers.</summary>
    private async Task<PlanDto> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var (plans, complete) = await WalkPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        if (!complete) throw new BillingException(503, "The plan list could not be read completely; try again.");
        throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ---------- identity ----------

    private async Task<(string Reference, string Email)> ResolveShopperAsync(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name);
        var appUser = string.IsNullOrWhiteSpace(name) ? null : await _users.FindByNameAsync(name);
        if (appUser?.UserName == null)
            throw new BillingException(401, "The signed-in user could not be identified.");
        return (appUser.UserName, appUser.Email ?? appUser.UserName);
    }

    internal static Task<M.Subscription> ReadSubscriptionAsync(MaxioAdvancedBillingClient client, MaxioCaller maxio, int id, CancellationToken ct)
        => ReadSub(client, maxio, id, ct);

    private static async Task<M.Subscription> ReadSub(MaxioAdvancedBillingClient client, MaxioCaller maxio, int id, CancellationToken ct)
    {
        var res = await maxio.Read<M.SubscriptionResponse, RawError>("ReadSubscription",
            () => client.Subscriptions.ReadSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest
            { SubscriptionId = id }, cancellationToken: ct));
        return res.Subscription ?? throw new BillingException(502, "Billing returned no subscription.");
    }

    private Task<M.Subscription> ReadSubscriptionAsync(int id, CancellationToken ct) => ReadSub(_client, _maxio, id, ct);

    /// <summary>Invariant: a subscription id in a route must belong to the caller. Not-owned looks exactly like absent.</summary>
    private async Task<M.Subscription> LoadOwnedAsync(int id, string reference, CancellationToken ct)
    {
        M.Subscription sub;
        try { sub = await ReadSubscriptionAsync(id, ct); }
        catch (BillingException b) when (b.StatusCode == 404) { throw NotFound(); }
        if (!string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal)) throw NotFound();
        return sub;
    }

    private static BillingException NotFound() => new(404, "Subscription not found.");

    internal static SubscriptionDto ToDto(M.Subscription s)
    {
        if (s.Id == null) throw new BillingException(502, "Billing returned a subscription without an id.");
        // Never guess: `paid` comes from the outstanding balance only.
        if (s.BalanceInCents == null) throw new BillingException(502, "The subscription's balance is unknown.");
        return new SubscriptionDto(s.Id.Value, s.State?.Value ?? "unknown", s.Product?.Handle, s.Product?.Name,
            s.BalanceInCents.Value <= 0, s.BalanceInCents.Value, s.CurrentPeriodEndsAt);
    }

    // ---------- subscribe ----------

    public Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, SubscribeRequest request, CancellationToken ct)
        => _maxio.Bounded(ct, async token =>
        {
            var (reference, email) = await ResolveShopperAsync(user);
            var plan = await RequireOfferedPlanAsync(request.PlanHandle, token);

            var key = $"sub:{reference}:{plan.Handle}";
            var subReference = Guid.NewGuid().ToString("N");
            var taken = await ClaimStore.TryClaimAsync(_claims, new BillingClaim(key, subReference), token); // claim first
            if (taken != null)
                throw new BillingException(409, taken.ResultId != null
                    ? $"Already subscribed to this plan (subscription {taken.ResultId}). Use restart if it was cancelled."
                    : "A subscription to this plan is already being created.");

            try
            {
                await EnsureCustomerAsync(reference, email, token);
                var sub = await CreateSubscriptionAsync(reference, plan.Handle, subReference, token);
                var claim = await _claims.GetByIdAsync(key, token);
                if (claim != null)
                {
                    claim.Complete(sub.Id?.ToString(CultureInfo.InvariantCulture) ?? "");
                    await _claims.UpdateAsync(claim, token);
                }
                return ToDto(await ReadSubscriptionAsync(sub.Id!.Value, token));
            }
            catch (BillingException b) when (b.StatusCode is >= 400 and < 500)
            {
                await ReleaseClaimAsync(key, token); // the provider refused: release
                throw;
            }
        });

    private async Task ReleaseClaimAsync(string key, CancellationToken ct)
    {
        try
        {
            var claim = await _claims.GetByIdAsync(key, ct);
            if (claim != null) await _claims.DeleteAsync(claim, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Could not release billing claim: {ex.Message}");
        }
    }

    private async Task<M.Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var res = await _maxio.Read<M.CustomerResponse, RawError>("ReadCustomerByReference",
                () => _client.Customers.ReadCustomerByReference(new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest
                { Reference = reference }, cancellationToken: ct));
            return res.Customer;
        }
        catch (BillingException b) when (b.StatusCode == 404) { return null; }
    }

    private async Task<M.Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(reference, ct);
        if (existing != null) return existing;

        var first = reference.Contains('@') ? reference[..reference.IndexOf('@')] : reference;
        var res = await _maxio.Write<M.CustomerResponse, CreateCustomerError>("CreateCustomer",
            () => _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new M.CreateCustomerRequest
                {
                    Customer = new M.CreateCustomer { FirstName = first, LastName = LAST_NAME, Email = email, Reference = reference }
                }
            }, MaxioCaller.NoRetry, ct),
            // Refusal remedy: a customer with this reference already exists (made by a concurrent request) -> use it.
            remedy: async ex =>
            {
                var again = await FindCustomerAsync(reference, ct);
                return again == null ? null : new M.CustomerResponse { Customer = again };
            },
            // Unknown outcome: re-read by the reference we sent.
            reread: async () =>
            {
                var again = await FindCustomerAsync(reference, ct);
                return again == null ? null : new M.CustomerResponse { Customer = again };
            });
        return res.Customer ?? throw new BillingException(502, "Billing returned no customer.");
    }

    private async Task<M.Subscription> CreateSubscriptionAsync(string customerReference, string planHandle, string subReference, CancellationToken ct)
    {
        var site = await _maxio.Read<M.SiteResponse, RawError>("ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct));
        // No card details are ever collected: bill by invoice/remittance.
        var method = site.Site.RelationshipInvoicingEnabled == true ? E.CollectionMethod.Remittance : E.CollectionMethod.Invoice;

        Task<M.SubscriptionResponse> Send() => _client.Subscriptions.CreateSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new M.CreateSubscriptionRequest
                {
                    Subscription = new M.CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerReference = customerReference,
                        PaymentCollectionMethod = method,
                        Reference = subReference,
                    }
                }
            }, MaxioCaller.NoRetry, ct);

        var res = await _maxio.Write<M.SubscriptionResponse, CreateSubscriptionError>("CreateSubscription", Send,
            detail: e => e.TryGetErrorListResponse1(out var l) ? MaxioCaller.Join(l.Errors) : null,
            // Refusal remedy: the customer is missing (deleted since the ensure step) -> create it, send once more.
            remedy: async ex =>
            {
                if (await FindCustomerAsync(customerReference, ct) != null) return null;
                var user = await _users.FindByNameAsync(customerReference);
                await EnsureCustomerAsync(customerReference, user?.Email ?? customerReference, ct);
                return await Send();
            },
            // Unknown outcome: find by the reference we sent.
            reread: async () =>
            {
                try
                {
                    return await _client.Subscriptions.FindSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = subReference }, cancellationToken: ct);
                }
                catch (ApiException<FindSubscriptionError> ex) when ((int)ex.StatusCode == 404) { return null; }
            });
        return res.Subscription ?? throw new BillingException(502, "Billing returned no subscription.");
    }

    // ---------- read ----------

    public Task<SubscriptionDto> GetSubscriptionAsync(ClaimsPrincipal user, int id, CancellationToken ct)
        => _maxio.Bounded(ct, async token =>
        {
            var (reference, _) = await ResolveShopperAsync(user);
            return ToDto(await LoadOwnedAsync(id, reference, token));
        });

    // ---------- pause / resume / cancel / restart ----------

    private static bool Is(M.Subscription s, params E.SubscriptionState[] states)
        => s.State != null && states.Any(x => s.State == x);

    public Task<SubscriptionDto> PauseAsync(ClaimsPrincipal user, int id, CancellationToken ct)
        => StateChangeAsync<PauseSubscriptionError>(user, id, ct, "PauseSubscription",
            allowed: s => Is(s, E.SubscriptionState.Active, E.SubscriptionState.Trialing),
            conflict: "Only an active or trialing subscription can be paused.",
            send: token => _client.SubscriptionStatus.PauseSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, MaxioCaller.NoRetry, token),
            landed: s => Is(s, E.SubscriptionState.OnHold),
            detail: e => e.TryGetErrorListResponse1(out var l) ? MaxioCaller.Join(l.Errors) : null);

    public Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal user, int id, CancellationToken ct)
        => StateChangeAsync<ResumeSubscriptionError>(user, id, ct, "ResumeSubscription",
            allowed: s => Is(s, E.SubscriptionState.OnHold),
            conflict: "Only a paused (on hold) subscription can be resumed.",
            send: token => _client.SubscriptionStatus.ResumeSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, MaxioCaller.NoRetry, token),
            landed: s => !Is(s, E.SubscriptionState.OnHold),
            detail: e => e.TryGetErrorListResponse1(out var l) ? MaxioCaller.Join(l.Errors) : null);

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int id, CancellationToken ct)
        => StateChangeAsync<CancelSubscriptionError>(user, id, ct, "CancelSubscription",
            allowed: s => !Is(s, E.SubscriptionState.Canceled, E.SubscriptionState.Expired),
            conflict: "The subscription is already cancelled.",
            send: token => _client.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, MaxioCaller.NoRetry, token),
            landed: s => Is(s, E.SubscriptionState.Canceled),
            detail: null);

    public Task<SubscriptionDto> RestartAsync(ClaimsPrincipal user, int id, CancellationToken ct)
        => StateChangeAsync<ReactivateSubscriptionError>(user, id, ct, "ReactivateSubscription",
            allowed: s => Is(s, E.SubscriptionState.Canceled, E.SubscriptionState.Unpaid, E.SubscriptionState.TrialEnded),
            conflict: "Only a cancelled subscription can be restarted.",
            send: token => _client.SubscriptionStatus.ReactivateSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new M.ReactivateSubscriptionRequest
                    {
                        PreserveBalance = true, // never silently forgive money the shopper owes
                        Resume = Resume.Bool(true),
                    }
                }, MaxioCaller.NoRetry, token),
            landed: s => Is(s, E.SubscriptionState.Active, E.SubscriptionState.Trialing),
            detail: e => e.TryGetErrorListResponse1(out var l) ? MaxioCaller.Join(l.Errors) : null);

    private Task<SubscriptionDto> StateChangeAsync<TError>(ClaimsPrincipal user, int id, CancellationToken ct, string operation,
        Func<M.Subscription, bool> allowed, string conflict,
        Func<CancellationToken, Task<M.SubscriptionResponse>> send, Func<M.Subscription, bool> landed,
        Func<TError, string?>? detail)
        => _maxio.Bounded(ct, async token =>
        {
            var (reference, _) = await ResolveShopperAsync(user);
            var current = await LoadOwnedAsync(id, reference, token);
            if (!allowed(current)) throw new BillingException(409, conflict);

            async Task<M.SubscriptionResponse?> Reread()
            {
                var now = await ReadSubscriptionAsync(id, token);
                return landed(now) ? new M.SubscriptionResponse { Subscription = now } : null;
            }

            await _maxio.Write<M.SubscriptionResponse, TError>(operation, () => send(token),
                detail: detail,
                // Refusal remedy: another request already did the work (already cancelled, already resumed...) -> answer with what is there.
                remedy: _ => Reread(),
                reread: Reread);
            return ToDto(await ReadSubscriptionAsync(id, token));
        });

    // ---------- switch plan ----------

    public Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int id, SwitchPlanRequest request, CancellationToken ct)
        => _maxio.Bounded(ct, async token =>
        {
            var (reference, _) = await ResolveShopperAsync(user);
            var current = await LoadOwnedAsync(id, reference, token);
            var plan = await RequireOfferedPlanAsync(request.NewPlanHandle, token);
            if (string.Equals(current.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                throw new BillingException(409, "The subscription is already on that plan.");

            async Task<M.SubscriptionResponse?> Reread()
            {
                var now = await ReadSubscriptionAsync(id, token);
                return string.Equals(now.Product?.Handle, plan.Handle, StringComparison.Ordinal)
                    ? new M.SubscriptionResponse { Subscription = now } : null;
            }

            if (Is(current, E.SubscriptionState.Active, E.SubscriptionState.Trialing))
            {
                Task<M.SubscriptionResponse> Migrate(bool preservePeriod) => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new M.SubscriptionProductMigrationRequest
                        {
                            Migration = new M.SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = preservePeriod }
                        }
                    }, MaxioCaller.NoRetry, token);

                await _maxio.Write<M.SubscriptionResponse, MigrateSubscriptionProductError>("MigrateSubscriptionProduct",
                    () => Migrate(true),
                    detail: e => e.TryGetErrorListResponse1(out var l) ? MaxioCaller.Join(l.Errors) : null,
                    // Refusal remedy: not eligible for a prorated migration -> clear the flag and send once more.
                    remedy: async ex => ex.Error.TryGetErrorListResponse1(out var l) &&
                                        (MaxioCaller.Join(l.Errors) ?? "").Contains("prorated", StringComparison.OrdinalIgnoreCase)
                        ? await Migrate(false) : null,
                    reread: Reread);
            }
            else
            {
                // Migration only accepts active/trialing; every other state (cancelled included) is changed in place.
                await _maxio.Write<M.SubscriptionResponse, UpdateSubscriptionError>("UpdateSubscription",
                    () => _client.Subscriptions.UpdateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new M.UpdateSubscriptionRequest
                            {
                                Subscription = new M.UpdateSubscription { ProductHandle = plan.Handle }
                            }
                        }, MaxioCaller.NoRetry, token),
                    detail: e => e.TryGetErrorListResponse1(out var l) ? MaxioCaller.Join(l.Errors) : null,
                    reread: Reread);
            }

            var after = await ReadSubscriptionAsync(id, token);
            if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                throw new BillingException(502, "Billing did not put the subscription on the new plan.");
            return ToDto(after);
        });

    // ---------- usage for a day ----------

    public Task<UsageResponse> UsageForDayAsync(ClaimsPrincipal user, int id, string? date, CancellationToken ct)
        => _maxio.Bounded(ct, async token =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required and must be formatted yyyy-MM-dd.");
            var (reference, _) = await ResolveShopperAsync(user);
            await LoadOwnedAsync(id, reference, token);

            var comps = await _maxio.Read<IReadOnlyList<M.SubscriptionComponentResponse>, RawError>("ListSubscriptionComponents",
                () => _client.SubscriptionComponents.ListSubscriptionComponents(
                    new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id },
                    cancellationToken: token));

            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = since.AddDays(1);
            var result = new List<UsageComponentDto>();
            var allComplete = true;
            foreach (var c in comps.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == E.ComponentKind.MeteredComponent))
            {
                var records = new List<UsageRecordDto>();
                var complete = false;
                for (var page = 1; page <= MAX_PAGES && !complete; page++)
                {
                    var batch = await _maxio.Read<IReadOnlyList<M.UsageResponse>, RawError>("ListUsages",
                        () => _client.SubscriptionComponents.ListUsages(
                            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                            {
                                SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                                ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                                SinceDate = since,
                                UntilDate = until,
                                Page = page,
                                PerPage = PAGE_SIZE,
                            }, cancellationToken: token));
                    foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                    {
                        // until_date is inclusive of midnight: keep only usage recorded on the requested day (site time).
                        if (u!.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                        records.Add(new UsageRecordDto(u.Id, u.CreatedAt, QuantityOf(u), u.Memo));
                    }
                    if (batch.Count < PAGE_SIZE) complete = true;
                }
                allComplete &= complete;
                result.Add(new UsageComponentDto(c!.ComponentId!.Value, c.Name, c.UnitName, records.Sum(r => r.Quantity), records, complete));
            }
            return new UsageResponse(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), id, result, allComplete);
        });

    private static decimal QuantityOf(M.Usage u)
    {
        var q = u.Quantity;
        if (q != null)
        {
            if (q.TryGetInt(out var i)) return i;
            if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        }
        throw new BillingException(502, "Billing returned a usage quantity that could not be read.");
    }
}
