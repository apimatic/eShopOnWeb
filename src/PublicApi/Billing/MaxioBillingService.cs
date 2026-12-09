using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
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
/// All Maxio interaction. Maxio is the system of record: a subscription belongs to a shopper when its
/// Maxio customer reference is "eshop-user:{jwt name}". Every shopper-facing operation reads the
/// subscription first and answers 404 unless it is the caller's.
/// </summary>
public class MaxioBillingService
{
    private const string BrandFamilyPrefix = "eshop-brand-";
    private const int PageSize = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan OpClaimTtl = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _log;
    private CancellationToken _t;
    private bool _lastFindWasDefinitive;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _db = db;
        _users = users;
        _log = log;
    }

    /// <summary>One total budget for the whole request, shared by every SDK and DB call inside it.</summary>
    private async Task<T> Bounded<T>(CancellationToken ct, Func<Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        _t = cts.Token;
        try { return await body(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing system did not answer in time.");
        }
    }

    // ---------------------------------------------------------------- error translation

    private static string Join(IEnumerable<string>? errors, string fallback)
    {
        var text = string.Join("; ", errors ?? []);
        return string.IsNullOrWhiteSpace(text) ? fallback : text;
    }

    private static string Describe(ApiException ex) => ex switch
    {
        ApiException<RawError> e => Raw(e.Error),
        ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var v) ? Join(v.Errors, "rejected") : OtherRaw(e.Error),
        ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var v) ? Join(v.Errors, "rejected") : OtherRaw(e.Error),
        ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var v) ? Join(v.Errors, "rejected") : OtherRaw(e.Error),
        ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var v) ? Join(v.Errors, "rejected") : OtherRaw(e.Error),
        ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var v) ? Join(v.Errors, "rejected") : OtherRaw(e.Error),
        ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var v) ? Join(v.Errors, "rejected") : OtherRaw(e.Error),
        ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var v) ? Join(v.Errors, "rejected") : OtherRaw(e.Error),
        ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var v) ? Join(v.Errors, "rejected") : OtherRaw(e.Error),
        ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out _) ? "customer rejected by billing system" : OtherRaw(e.Error),
        ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var v)
            ? string.Join("; ", v.Errors?.Select(kv => $"{kv.Key}: {kv.Value}") ?? []) : OtherRaw(e.Error),
        ApiException<CancelSubscriptionError> e => e.Error.TryGetRawError(out var r) ? Raw(r) : "rejected",
        _ => "rejected",
    };

    private static string OtherRaw(ApiError e) => e.TryGetRawError(out var r) ? Raw(r) : "rejected";

    private static string Raw(RawError r)
    {
        try
        {
            var s = r.ReadAsString();
            return string.IsNullOrWhiteSpace(s) ? $"HTTP {(int)r.StatusCode}" : s.Length > 500 ? s[..500] : s;
        }
        catch { return $"HTTP {(int)r.StatusCode}"; }
    }

    private BillingException Translate(ApiException ex, string what)
    {
        var code = (int)ex.StatusCode;
        _log.LogWarning("Maxio {What} failed with HTTP {Status}", what, code);
        var reason = Describe(ex);
        return code switch
        {
            404 => new BillingException(404, $"{what}: not found in billing system.", ex),
            401 or 403 => new BillingException(502, "Billing system unavailable.", ex),
            429 => new BillingException(503, "Billing system is busy; try again shortly.", ex),
            >= 400 and < 500 => new BillingException(422, $"{what} refused by billing system: {reason}", ex),
            _ => new BillingException(502, "Billing system error.", ex),
        };
    }

    /// <summary>Runs one SDK call and maps every failure to a BillingException (or UnknownOutcome for transport faults).</summary>
    private async Task<T> Call<T>(string what, Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode >= 400 && (int)ex.StatusCode < 500) throw Translate(ex, what);
            throw new BillingException(502, "Billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex) { throw Translate(ex, what); }
        catch (SdkConnectionException ex) { throw new UnknownOutcome(what, ex); } // includes SdkTimeoutException
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing system unavailable.", ex);
        }
    }

    /// <summary>A write whose connection failed after Maxio may have acted.</summary>
    private sealed class UnknownOutcome : Exception
    {
        public string What { get; }
        public UnknownOutcome(string what, Exception inner) : base(what, inner) { What = what; }
    }

    private static BillingException Unsettled(UnknownOutcome u) =>
        new(502, $"{u.What}: the billing system did not answer and the outcome could not be confirmed; check before retrying.", u);

    /// <summary>A read: a connection failure is a plain 502.</summary>
    private async Task<T> Read<T>(string what, Func<Task<T>> call)
    {
        try { return await Call(what, call); }
        catch (UnknownOutcome u) { throw new BillingException(502, $"{u.What}: billing system unreachable.", u); }
    }

    // ---------------------------------------------------------------- claims (local store)

    /// <summary>Insert-or-fail on the primary key: the store refuses the second concurrent caller.</summary>
    private async Task<bool> TryClaim(string key, string? value = null, TimeSpan? ttl = null)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                _db.MaxioClaims.Add(new MaxioClaim { Key = key, Value = value });
                await _db.SaveChangesAsync(_t);
                return true;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.ChangeTracker.Clear();
                if (ttl is null || attempt == 1) return false;
                var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, _t);
                if (existing is not null && DateTime.UtcNow - existing.CreatedUtc > ttl) await Release(key);
                else return false;
            }
        }
        return false;
    }

    private async Task Release(string key)
    {
        try
        {
            var c = await _db.MaxioClaims.FirstOrDefaultAsync(x => x.Key == key, CancellationToken.None);
            if (c is not null)
            {
                _db.MaxioClaims.Remove(c);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            _log.LogError(ex, "Could not release claim {Key}", key);
        }
    }

    private async Task SetClaimValue(string key, string value)
    {
        var c = await _db.MaxioClaims.FirstOrDefaultAsync(x => x.Key == key, CancellationToken.None);
        if (c is null) return;
        c.Value = value;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Per-subscription mutex for state-changing operations.</summary>
    private async Task<T> WithOpClaim<T>(int subscriptionId, string op, Func<Task<T>> body)
    {
        var key = $"op:{subscriptionId}:{op}";
        if (!await TryClaim(key, null, OpClaimTtl))
            throw new BillingException(409, "Another operation on this subscription is in progress; try again shortly.");
        try { return await body(); }
        finally { await Release(key); }
    }

    // ---------------------------------------------------------------- identity / ownership

    public static string CustomerReference(string userName) => $"eshop-user:{userName.Trim().ToLowerInvariant()}";

    private async Task<Subscription> GetOwned(int subscriptionId, string userName)
    {
        SubscriptionResponse resp;
        try
        {
            resp = await Read("Subscription lookup", () => _client.Subscriptions.ReadSubscription(
                new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: _t));
        }
        catch (BillingException ex) when (ex.Status == 404 || ex.Status == 422)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        var sub = resp.Subscription;
        if (sub is null || !string.Equals(sub.Customer?.Reference, CustomerReference(userName), StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task EnsureCustomer(string userName)
    {
        var reference = CustomerReference(userName);
        if (await CustomerExists(reference)) return;

        var claimKey = $"customer:{reference}";
        if (!await TryClaim(claimKey))
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, _t);
                if (await CustomerExists(reference)) return;
            }
            throw new BillingException(409, "Billing account is being created; try again shortly.");
        }

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email ?? userName;
        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        try
        {
            await Call("Customer creation", () => _client.Customers.CreateCustomer(
                new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = reference,
                        }
                    }
                }, cancellationToken: _t));
        }
        catch (UnknownOutcome u)
        {
            if (await CustomerExists(reference)) return;
            _log.LogError("Customer creation outcome unknown for {Ref}", reference);
            throw Unsettled(u);
        }
        catch
        {
            await Release(claimKey);
            throw;
        }
    }

    private async Task<bool> CustomerExists(string reference)
    {
        try
        {
            var r = await Read("Customer lookup", () => _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: _t));
            return r.Customer?.Id is not null;
        }
        catch (BillingException ex) when (ex.Status == 404) { return false; }
    }

    // ---------------------------------------------------------------- plans

    private static int? BrandIdOf(Product p)
    {
        var h = p.ProductFamily?.Handle;
        if (h is null || !h.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)) return null;
        return int.TryParse(h[BrandFamilyPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    /// <summary>The plans a shopper may subscribe to, plus whether the read was cut short.</summary>
    private async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlans()
    {
        var brandIds = (await _db.CatalogBrands.AsNoTracking().Select(b => b.Id).ToListAsync(_t)).ToHashSet();
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var p0 = page;
            var batch = await Read("Plan list", () => _client.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = p0, PerPage = PageSize }, cancellationToken: _t));
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p is null || p.Id is null || p.Handle is null || p.ArchivedAt is not null) continue;
                if (p.RequireCreditCard == true) continue;
                var brand = BrandIdOf(p);
                if (brand is null || !brandIds.Contains(brand.Value)) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, cents, cents / 100m,
                    p.Interval is null ? null : $"{p.Interval} {p.IntervalUnit}", brand.Value));
            }
            if (batch.Count < PageSize) break;
        }
        return (plans, truncated);
    }

    private async Task<PlanDto> RequireOffered(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlans();
        var plan = plans.FirstOrDefault(p => p.Handle == handle);
        if (plan is null)
        {
            if (truncated) throw new BillingException(503, "Plan catalog could not be read completely; try again later.");
            throw new BillingException(404, $"Plan '{handle}' is not available for subscription.");
        }
        return plan;
    }

    public Task<PlansResponse> ListPlans(CancellationToken ct) => Bounded(ct, async () =>
    {
        var (plans, truncated) = await OfferedPlans();
        return new PlansResponse(plans, truncated);
    });

    // ---------------------------------------------------------------- subscriptions

    private static SubscriptionDto ToDto(Subscription s, IReadOnlyList<string>? warnings = null)
    {
        if (s.Id is null) throw new BillingException(502, "Billing system returned a subscription without an id.");
        if (s.BalanceInCents is null) throw new BillingException(502, "Billing system did not report the subscription balance.");
        return new SubscriptionDto(s.Id.Value, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.BalanceInCents,
            s.BalanceInCents <= 0, s.CurrentPeriodEndsAt, s.NextAssessmentAt, warnings);
    }

    public Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken ct) => Bounded(ct, async () =>
    {
        var plan = await RequireOffered(planHandle);
        await EnsureCustomer(userName);

        var site = await Read("Site lookup", () => _client.Sites.ReadSite(cancellationToken: _t));
        var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var reference = CustomerReference(userName);
        var claimKey = $"sub:{reference}:{plan.Handle}";
        var subRef = Guid.NewGuid().ToString("N");
        if (!await TryClaim(claimKey, subRef))
            throw new BillingException(409, $"You already hold (or are creating) a subscription to '{plan.Handle}'; restart or switch it instead.");

        SubscriptionResponse resp;
        try
        {
            resp = await Call("Subscription creation", () => _client.Subscriptions.CreateSubscription(
                new Req.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerReference = reference,
                            PaymentCollectionMethod = method,
                            Reference = subRef,
                        }
                    }
                }, cancellationToken: _t));
        }
        catch (UnknownOutcome u)
        {
            var found = await FindByReference(subRef);
            if (found?.Id is null)
            {
                if (_lastFindWasDefinitive) await Release(claimKey);
                throw Unsettled(u);
            }
            await SetClaimValue(claimKey, found.Id.Value.ToString(CultureInfo.InvariantCulture));
            return ToDto(found);
        }
        catch
        {
            await Release(claimKey);
            throw;
        }
        var sub = resp.Subscription ?? throw new BillingException(502, "Billing system returned no subscription.");
        if (sub.Id is not null) await SetClaimValue(claimKey, sub.Id.Value.ToString(CultureInfo.InvariantCulture));
        return ToDto(sub);
    });

    private async Task<Subscription?> FindByReference(string subRef)
    {
        _lastFindWasDefinitive = false;
        try
        {
            var r = await _client.Subscriptions.FindSubscription(
                new Req.Subscriptions.FindSubscriptionRequest { Reference = subRef }, cancellationToken: _t);
            _lastFindWasDefinitive = true;
            return r.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when ((int)ex.StatusCode == 404)
        {
            _lastFindWasDefinitive = true;
            return null;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            return null;
        }
    }

    public Task<SubscriptionDto> GetSubscription(string userName, int id, CancellationToken ct) => Bounded(ct, async () =>
        ToDto(await GetOwned(id, userName)));

    public Task<SubscriptionDto> Pause(string userName, int id, CancellationToken ct) => Bounded(ct, async () =>
    {
        var sub = await GetOwned(id, userName);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"Only an active or trialing subscription can be paused (state: {sub.State?.Value}).");
        var next = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt;
        if (next is not null && next.Value - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next renewal.");
        return await WithOpClaim(id, "pause", () => StateChange(id, "Pause",
            () => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: _t),
            s => s.State == SubscriptionState.OnHold));
    });

    public Task<SubscriptionDto> Resume(string userName, int id, CancellationToken ct) => Bounded(ct, async () =>
    {
        var sub = await GetOwned(id, userName);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"Only a paused (on hold) subscription can be resumed (state: {sub.State?.Value}).");
        return await WithOpClaim(id, "resume", () => StateChange(id, "Resume",
            () => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: _t),
            s => s.State != SubscriptionState.OnHold));
    });

    public Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken ct) => Bounded(ct, async () =>
    {
        var sub = await GetOwned(id, userName);
        if (sub.State == SubscriptionState.Canceled)
            throw new BillingException(409, "Subscription is already canceled.");
        return await WithOpClaim(id, "cancel", () => StateChange(id, "Cancel",
            () => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: _t),
            s => s.State == SubscriptionState.Canceled));
    });

    public Task<SubscriptionDto> Restart(string userName, int id, CancellationToken ct) => Bounded(ct, async () =>
    {
        var sub = await GetOwned(id, userName);
        if (sub.State != SubscriptionState.Canceled && sub.State != SubscriptionState.Unpaid && sub.State != SubscriptionState.TrialEnded)
            throw new BillingException(409, $"Only a canceled subscription can be restarted (state: {sub.State?.Value}).");
        return await WithOpClaim(id, "restart", () => StateChange(id, "Restart",
            () => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true },
            }, cancellationToken: _t),
            s => s.State != SubscriptionState.Canceled));
    });

    /// <summary>Runs a status-changing write; on an unknown outcome re-reads the subscription to settle it.</summary>
    private async Task<SubscriptionDto> StateChange(int id, string what, Func<Task<SubscriptionResponse>> call, Func<Subscription, bool> achieved)
    {
        try
        {
            var resp = await Call(what, call);
            var s = resp.Subscription ?? throw new BillingException(502, "Billing system returned no subscription.");
            return ToDto(s);
        }
        catch (UnknownOutcome u)
        {
            var current = await ReReadQuietly(id);
            if (current is not null && achieved(current)) return ToDto(current);
            if (current is not null)
                throw new BillingException(502, $"{what}: the billing system did not answer; the subscription was not changed. Try again.", u);
            _log.LogError("{What} on subscription {Id}: outcome unknown", what, id);
            throw Unsettled(u);
        }
    }

    private async Task<Subscription?> ReReadQuietly(int id)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: _t);
            return r.Subscription;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException) { return null; }
    }

    public Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken ct) => Bounded(ct, async () =>
    {
        var sub = await GetOwned(id, userName);
        var plan = await RequireOffered(planHandle);
        var currentHandle = sub.Product?.Handle;
        if (currentHandle == plan.Handle)
            throw new BillingException(409, "The subscription is already on that plan.");

        var reference = CustomerReference(userName);
        var newKey = $"sub:{reference}:{plan.Handle}";
        var oldKey = currentHandle is null ? null : $"sub:{reference}:{currentHandle}";
        var warnings = new List<string>();

        var state = sub.State;
        var migrate = state == SubscriptionState.Active || state == SubscriptionState.Trialing;
        var productChange = state == SubscriptionState.Canceled || state == SubscriptionState.Unpaid || state == SubscriptionState.TrialEnded;
        if (!migrate && !productChange)
            throw new BillingException(409, $"A subscription in state '{state?.Value}' cannot be switched right now.");
        var currentFamily = sub.Product?.ProductFamily?.Handle;
        if (currentFamily is not null && !string.Equals(currentFamily, BrandFamilyPrefix + plan.BrandId, StringComparison.Ordinal))
            warnings.Add("Switching to a plan of another brand does not carry over components or coupons.");

        if (!await TryClaim(newKey, id.ToString(CultureInfo.InvariantCulture)))
            throw new BillingException(409, "You already hold a subscription to that plan.");

        var applied = false;
        try
        {
            var result = await WithOpClaim(id, "switch", async () =>
            {
                SubscriptionResponse resp;
                try
                {
                    resp = migrate
                        ? await Call("Plan switch", () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = id,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                                }
                            }, cancellationToken: _t))
                        : await Call("Plan switch", () => _client.Subscriptions.UpdateSubscription(
                            new Req.Subscriptions.UpdateSubscriptionOperationRequest
                            {
                                SubscriptionId = id,
                                Body = new UpdateSubscriptionRequest
                                {
                                    Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                                }
                            }, cancellationToken: _t));
                }
                catch (UnknownOutcome u)
                {
                    var current = await ReReadQuietly(id);
                    if (current?.Product?.Handle == plan.Handle) { applied = true; return ToDto(current, warnings); }
                    if (current is not null)
                        throw new BillingException(502, "Plan switch: the billing system did not answer; the plan was not changed. Try again.", u);
                    applied = true; // unknown: keep the new claim so a retry cannot double-book
                    throw Unsettled(u);
                }
                var s = resp.Subscription ?? throw new BillingException(502, "Billing system returned no subscription.");
                applied = true;
                if (s.Product?.Handle != plan.Handle)
                    throw new BillingException(502, "Billing system did not apply the plan switch.");
                return ToDto(s, warnings);
            });
            if (oldKey is not null) await Release(oldKey);
            return result;
        }
        catch
        {
            if (!applied) await Release(newKey);
            throw;
        }
    });

    // ---------------------------------------------------------------- usage

    public Task<UsageDayDto> UsageForDay(string userName, int id, string? date, CancellationToken ct) => Bounded(ct, async () =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        await GetOwned(id, userName);

        var comps = await Read("Component list", () => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: _t));
        var metered = comps.Select(c => c.Component)
            .Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt is null)
            .ToList();

        // since is midnight of its date, until leaves out usage after midnight of its date: widen by a day each
        // side and keep only the usages whose own date is the requested one.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var truncated = false;
        var result = new List<UsageComponentDto>();
        foreach (var c in metered)
        {
            var componentId = c!.ComponentId!.Value;
            var records = new List<UsageRecordDto>();
            decimal total = 0;
            var numeric = true;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var p0 = page;
                var batch = await Read("Usage list", () => _client.SubscriptionComponents.ListUsages(
                    new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = p0,
                        PerPage = PageSize,
                    }, cancellationToken: _t));
                foreach (var item in batch)
                {
                    var u = item.Usage;
                    if (u.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    string? q = null;
                    if (u.Quantity is not null)
                    {
                        if (u.Quantity.TryGetInt(out var qi)) { q = qi.ToString(CultureInfo.InvariantCulture); total += qi; }
                        else if (u.Quantity.TryGetString(out var qs))
                        {
                            q = qs;
                            if (decimal.TryParse(qs, NumberStyles.Float, CultureInfo.InvariantCulture, out var qd)) total += qd;
                            else numeric = false;
                        }
                    }
                    records.Add(new UsageRecordDto(u.Id, q, u.Memo, u.CreatedAt));
                }
                if (batch.Count < PageSize) break;
            }
            result.Add(new UsageComponentDto(componentId, c.Name, numeric ? total : null, records));
        }
        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    });

    // ---------------------------------------------------------------- staff

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > 60 ? s[..60].Trim('-') : s;
    }

    public Task<PlanCreatedDto> CreatePlan(CreatePlanRequest req, CancellationToken ct) => Bounded(ct, async () =>
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        var slug = Slug(req.Name);
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        if (req.MonthlyPrice is null || req.MonthlyPrice < 0 || decimal.Round(req.MonthlyPrice.Value, 2) != req.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice is required, must not be negative and may have at most 2 decimals.");
        if (req.BrandId is null) throw new BillingException(400, "brandId is required.");
        var brand = await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == req.BrandId, _t);
        if (brand is null) throw new BillingException(400, $"Brand {req.BrandId} is not a brand of the shop's catalog.");

        var familyHandle = BrandFamilyPrefix + brand.Id;
        await EnsureFamily(brand.Id, brand.Brand, familyHandle);

        var handle = $"eshop-{brand.Id}-{slug}";
        var claimKey = $"plan:{handle}";
        if (!await TryClaim(claimKey))
            throw new BillingException(409, $"A plan '{req.Name}' already exists for this brand.");
        var cents = (long)decimal.Round(req.MonthlyPrice.Value * 100m);
        try
        {
            var resp = await Call("Plan creation", () => _client.Products.CreateProduct(
                new Req.Products.CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = req.Name.Trim(),
                            Description = req.Name.Trim(),
                            Handle = handle,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: _t));
            var p = resp.Product ?? throw new BillingException(502, "Billing system returned no product.");
            return new PlanCreatedDto(p.Id ?? 0, p.Handle ?? handle, p.Name ?? req.Name, p.PriceInCents ?? cents, brand.Id);
        }
        catch (UnknownOutcome u)
        {
            try
            {
                var found = await _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: _t);
                if (found.Product is { } p)
                    return new PlanCreatedDto(p.Id ?? 0, p.Handle ?? handle, p.Name ?? req.Name, p.PriceInCents ?? cents, brand.Id);
            }
            catch (ApiException<RawError> e) when ((int)e.StatusCode == 404) { await Release(claimKey); }
            catch (Exception e) when (e is SdkException or OperationCanceledException) { }
            throw Unsettled(u);
        }
        catch (BillingException ex) when (ex.Status != 502)
        {
            await Release(claimKey);
            if (ex.Status == 422) throw new BillingException(409, ex.Message, ex);
            throw;
        }
    });

    private async Task EnsureFamily(int brandId, string brandName, string handle)
    {
        if (await FamilyExists(handle)) return;
        var claimKey = $"family:{brandId}";
        if (!await TryClaim(claimKey))
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, _t);
                if (await FamilyExists(handle)) return;
            }
            throw new BillingException(409, "Brand is being set up in the billing system; try again shortly.");
        }
        try
        {
            await Call("Brand setup", () => _client.ProductFamilies.CreateProductFamily(
                new Req.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle }
                    }
                }, cancellationToken: _t));
        }
        catch (UnknownOutcome u)
        {
            if (await FamilyExists(handle)) return;
            throw Unsettled(u);
        }
        catch (BillingException ex) when (ex.Status == 422)
        {
            if (await FamilyExists(handle)) return; // handle already taken: the family exists
            await Release(claimKey);
            throw;
        }
        catch
        {
            await Release(claimKey);
            throw;
        }
    }

    private async Task<bool> FamilyExists(string handle)
    {
        var list = await Read("Brand lookup", () => _client.ProductFamilies.ListProductFamilies(
            new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: _t));
        return list.Any(f => f.ProductFamily?.Handle == handle);
    }

    public Task<CurrencyPriceDto> AddCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct) => Bounded(ct, async () =>
    {
        if (string.IsNullOrWhiteSpace(req.Currency) || !Regex.IsMatch(req.Currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency must be a 3-letter ISO code.");
        if (req.Price is null || req.Price < 0 || req.Price != decimal.Truncate(req.Price.Value) || req.Price > int.MaxValue)
            throw new BillingException(400, "price is required and must be a whole, non-negative number.");
        var currency = req.Currency.Trim().ToUpperInvariant();

        var product = (await Read("Plan lookup", () => _client.Products.ReadProduct(
            new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: _t))).Product;
        if (product is null || BrandIdOf(product) is null)
            throw new BillingException(404, "Plan not found.");
        if (product.TrialPriceInCents is not null)
            throw new BillingException(409, "Plans with a trial price cannot be priced in another currency here.");
        var pricePoint = product.DefaultProductPricePointId ?? throw new BillingException(502, "Plan has no default price point.");

        var site = (await Read("Site lookup", () => _client.Sites.ReadSite(cancellationToken: _t))).Site;
        var allowed = site?.NonPrimaryCurrencies ?? [];
        if (!allowed.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(400, $"{currency} is not an additional currency enabled on the billing site.");

        var claimKey = $"price:{planId}:{currency}";
        if (!await TryClaim(claimKey))
            throw new BillingException(409, $"{currency} already has a price for this plan.");
        try
        {
            var resp = await Call("Currency price", () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePoint,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)req.Price.Value, Role = CurrencyPriceRole.Baseline }]
                    }
                }, cancellationToken: _t));
            var made = resp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto(planId, currency, made?.FormattedPrice);
        }
        catch (UnknownOutcome u)
        {
            try
            {
                var list = await _client.ProductPricePoints.ListProductPricePoints(
                    new Req.ProductPricePoints.ListProductPricePointsRequest { ProductId = planId, CurrencyPrices = true }, cancellationToken: _t);
                var pp = list.PricePoints?.FirstOrDefault(p => p.Id == pricePoint);
                var cp = pp?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                if (cp is not null) return new CurrencyPriceDto(planId, currency, cp.FormattedPrice);
                await Release(claimKey);
            }
            catch (Exception e) when (e is SdkException or OperationCanceledException) { }
            throw Unsettled(u);
        }
        catch (BillingException ex) when (ex.Status != 502)
        {
            await Release(claimKey);
            throw;
        }
    });

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct) => Bounded(ct, async () =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        Subscription sub;
        try
        {
            sub = (await Read("Subscription lookup", () => _client.Subscriptions.ReadSubscription(
                new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: _t))).Subscription
                ?? throw new BillingException(404, "Subscription not found.");
        }
        catch (BillingException ex) when (ex.Status == 422) { throw new BillingException(404, "Subscription not found."); }

        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"The next billing date can only be set on an active or trialing subscription (state: {sub.State?.Value}).");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new BillingException(409, "This subscription bills on a fixed calendar day; its next billing date cannot be moved.");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new BillingException(400, "date must be in the future.");
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (sub.ExpiresAt is not null && sub.ExpiresAt < target)
            throw new BillingException(409, "date is after the subscription's expiry.");

        return await WithOpClaim(id, "next-billing", async () =>
        {
            try
            {
                await Call("Next billing date", () => _client.Subscriptions.UpdateSubscription(
                    new Req.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                    }, cancellationToken: _t));
            }
            catch (UnknownOutcome u)
            {
                var cur = await ReReadQuietly(id);
                if (cur?.CurrentPeriodEndsAt is null || DateOnly.FromDateTime(cur.CurrentPeriodEndsAt.Value.ToOffset(offset).DateTime) != day)
                    throw Unsettled(u);
            }
            var after = (await Read("Subscription lookup", () => _client.Subscriptions.ReadSubscription(
                new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: _t))).Subscription
                ?? throw new BillingException(502, "Billing system returned no subscription.");
            if (after.CurrentPeriodEndsAt is null ||
                DateOnly.FromDateTime(after.CurrentPeriodEndsAt.Value.ToOffset(offset).DateTime) != day)
                throw new BillingException(502, "Billing system did not apply the new billing date.");
            return ToDto(after);
        });
    });
}
