using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Rq = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A refusal the endpoint answers as a 4xx (or 5xx for provider/unknown outcomes) with a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public bool FromMaxio { get; }
    public BillingException(int status, string message, bool fromMaxio = false) : base(message)
    {
        Status = status;
        FromMaxio = fromMaxio;
    }
}

/// <summary>A write whose connection failed: Maxio may or may not have acted.</summary>
public class OutcomeUnknownException : Exception
{
    public OutcomeUnknownException(Exception inner) : base("outcome unknown", inner) { }
}

public record PlanDto(int Id, string Handle, string Name, string? Description, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit, string? Brand);

public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool Paid, long BalanceInCents, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt, string? Currency);

public record UsageRow(long? Id, string? Memo, decimal? Quantity, DateTimeOffset? CreatedAt);
public record ComponentUsage(int ComponentId, string? Name, string? UnitName, List<UsageRow> Usages);

/// <summary>All Maxio traffic of the PublicApi. Every public method is bounded by the caller's token (see Budget).</summary>
public class MaxioBilling
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan LockExpiry = TimeSpan.FromMinutes(2);
    private const int PerPage = 200;
    private const int MaxPages = 25;
    // Writes are never resent by the SDK; the unknown-outcome path owns ambiguity.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly ILogger<MaxioBilling> _log;

    public MaxioBilling(MaxioAdvancedBillingClient client, CatalogContext db, ILogger<MaxioBilling> log)
    {
        _client = client;
        _db = db;
        _log = log;
    }

    // ---------------------------------------------------------------- error ladder

    private static BillingException FromStatus(HttpStatusCode status, string? detail)
    {
        var code = (int)status;
        var text = string.IsNullOrWhiteSpace(detail) ? $"Maxio refused the request (HTTP {code})." : $"Maxio: {detail}";
        return code switch
        {
            401 or 403 => new BillingException(502, "Billing provider is not available.", true),
            429 => new BillingException(503, "Billing provider is busy, try again later.", true),
            404 => new BillingException(404, text, true),
            >= 400 and < 500 => new BillingException(code, text, true),
            _ => new BillingException(502, "Billing provider failed.", true),
        };
    }

    private static string? ListOrRaw(ApiError e, ErrorListResponse1? list) =>
        list is { Errors.Count: > 0 } ? string.Join("; ", list.Errors) : e.TryGetRawError(out var r) ? Safe(r) : null;

    private static string? Safe(RawError r)
    {
        try { return r.ReadAsString(); } catch { return null; }
    }

    /// <summary>A read: every SDK failure becomes a BillingException.</summary>
    private async Task<T> Read<T, TErr>(Func<Task<T>> call, Func<TErr, string?>? detail = null) where TErr : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            throw FromStatus(ex.StatusCode, detail?.Invoke(ex.Error));
        }
        catch (ResponseDeserializationException ex)
        {
            _log.LogWarning("Maxio body unreadable (HTTP {Status}): {Call}", (int)ex.StatusCode, ex.Message);
            if ((int)ex.StatusCode is >= 200 and < 300) throw new BillingException(502, "Billing provider answered unreadably.", true);
            throw FromStatus(ex.StatusCode, null);
        }
        catch (ApiException ex)
        {
            // an error body typed for a different operation shape: keep the status
            throw FromStatus(ex.StatusCode, null);
        }
        catch (SdkTimeoutException) { throw new BillingException(504, "Billing provider did not answer in time."); }
        catch (SdkConnectionException) { throw new BillingException(502, "Billing provider is unreachable."); }
        catch (AuthSchemeException) { throw new BillingException(502, "Billing provider credentials are not usable."); }
    }

    /// <summary>A write: a transport failure means the outcome is unknown and is surfaced as such for the caller to settle.</summary>
    private async Task<T> Write<T, TErr>(Func<Task<T>> call, Func<TErr, string?>? detail = null) where TErr : class
    {
        try
        {
            return await call();
        }
        catch (SdkConnectionException ex) { throw new OutcomeUnknownException(ex); }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300) { throw new OutcomeUnknownException(ex); }
        catch (ApiException<TErr> ex) { throw FromStatus(ex.StatusCode, detail?.Invoke(ex.Error)); }
        catch (ResponseDeserializationException ex) { throw FromStatus(ex.StatusCode, null); }
        catch (ApiException ex) { throw FromStatus(ex.StatusCode, null); }
        catch (AuthSchemeException) { throw new BillingException(502, "Billing provider credentials are not usable."); }
    }

    // ---------------------------------------------------------------- claims

    private async Task<T> WithLock<T>(string key, string? value, Func<Task<T>> body)
    {
        var cutoff = DateTimeOffset.UtcNow - LockExpiry;
        var stale = (await _db.MaxioClaims.Where(c => c.Key == key).ToListAsync()).Where(c => c.ClaimedAt < cutoff).ToList();
        if (stale.Count > 0)
        {
            _db.MaxioClaims.RemoveRange(stale);
            await _db.SaveChangesAsync();
        }

        var claim = new MaxioClaim { Key = key, Value = value, ClaimedAt = DateTimeOffset.UtcNow };
        try
        {
            _db.MaxioClaims.Add(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "Another request for the same operation is in progress or already done.");
        }

        var unknown = false;
        try
        {
            return await body();
        }
        catch (OutcomeUnknownException)
        {
            unknown = true; // the claim stays until it expires, so nobody repeats a write that may have landed
            throw;
        }
        finally
        {
            if (!unknown) await ReleaseAsync(claim);
        }
    }

    private async Task ReleaseAsync(MaxioClaim claim)
    {
        try
        {
            if (_db.Entry(claim).State == EntityState.Detached) _db.Attach(claim);
            _db.MaxioClaims.Remove(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not release claim {Key}; it expires on its own.", claim.Key);
        }
    }

    // ---------------------------------------------------------------- plans

    private static PlanDto ToPlan(Product p) => new(
        p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, p.PriceInCents ?? 0, (p.PriceInCents ?? 0) / 100m,
        p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);

    /// <summary>The plans this application offers: non-archived products. Truncated is true when the page cap was hit.</summary>
    public async Task<(List<Product> Plans, bool Truncated)> OfferedPlansAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await Read<IReadOnlyList<ProductResponse>, RawError>(() => _client.Products.ListProducts(
                new Rq.Products.ListProductsRequest { Page = page, PerPage = PerPage, IncludeArchived = false }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product).Where(p => !string.IsNullOrWhiteSpace(p.Handle))); // a plan without a handle cannot be subscribed to
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    public async Task<(List<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct)
    {
        var (plans, truncated) = await OfferedPlansAsync(ct);
        return (plans.Select(ToPlan).ToList(), truncated);
    }

    private async Task<Product> RequireOfferedAsync(Func<Product, bool> match, string what, CancellationToken ct)
    {
        var (plans, truncated) = await OfferedPlansAsync(ct);
        var found = plans.FirstOrDefault(match);
        if (found != null) return found;
        if (truncated) throw new BillingException(503, "The plan list is incomplete; try again later.");
        throw new BillingException(404, $"{what} is not a plan on offer.");
    }

    private static string RequireHandle(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        return handle.Trim();
    }

    // ---------------------------------------------------------------- customers

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(
                new Rq.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            return await Read<Customer?, RawError>(() => throw ex);
        }
    }

    private async Task<int> EnsureCustomerAsync(string identity, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(identity, ct);
        if (existing?.Id != null) return existing.Id.Value;

        if (!identity.Contains('@') || identity.StartsWith('@') || identity.EndsWith('@'))
            throw new BillingException(422, "The signed-in identity is not an email address, so no billing customer can be created.");

        try
        {
            return await WithLock($"customer:{identity}", null, async () =>
            {
                try
                {
                    var created = await Write<CustomerResponse, CreateCustomerError>(() => _client.Customers.CreateCustomer(
                        new Rq.Customers.CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer
                                {
                                    FirstName = identity[..identity.IndexOf('@')],
                                    LastName = "Shopper",
                                    Email = identity,
                                    Reference = identity,
                                }
                            }
                        }, NoRetry, ct), e => e.TryGetCustomerErrorResponse1(out var c) ? c.Errors?.ToString() : null);
                    return created.Customer.Id ?? throw new BillingException(502, "Billing provider returned a customer without an id.");
                }
                catch (OutcomeUnknownException)
                {
                    // settle: re-read by the reference we sent
                    var found = await FindCustomerAsync(identity, ct);
                    if (found?.Id != null) return found.Id.Value;
                    throw new BillingException(502, "The customer could not be created (outcome checked: not created).");
                }
                catch (BillingException ex) when (ex.FromMaxio && ex.Status == 422)
                {
                    // refusal remedy: a customer with this reference already exists (made by another request)
                    var found = await FindCustomerAsync(identity, ct);
                    if (found?.Id != null) return found.Id.Value;
                    throw;
                }
            });
        }
        catch (BillingException ex) when (!ex.FromMaxio && ex.Status == 409)
        {
            // another request is creating the same customer right now: use what it made
            var found = await FindCustomerAsync(identity, ct);
            if (found?.Id != null) return found.Id.Value;
            throw;
        }
    }

    // ---------------------------------------------------------------- subscriptions

    public static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents is null)
            throw new BillingException(502, "Billing provider did not report the subscription balance.");
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.BalanceInCents <= 0,
            s.BalanceInCents.Value, s.CurrentPeriodEndsAt, s.CanceledAt, s.Currency);
    }

    private async Task<Subscription> ReadSubAsync(int id, CancellationToken ct) =>
        (await Read<SubscriptionResponse, RawError>(() => _client.Subscriptions.ReadSubscription(
            new Rq.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription
        ?? throw new BillingException(502, "Billing provider returned an empty subscription.");

    /// <summary>The caller's own subscription; anything else (missing or someone else's) is a 404.</summary>
    private async Task<Subscription> OwnedAsync(string identity, int id, CancellationToken ct)
    {
        Subscription s;
        try { s = await ReadSubAsync(id, ct); }
        catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!string.Equals(s.Customer?.Reference, identity, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string identity, int id, CancellationToken ct) =>
        ToDto(await OwnedAsync(identity, id, ct));

    private static readonly HashSet<string> EndedStates = new() { "canceled", "expired", "failed_to_create" };

    public async Task<SubscriptionDto> SubscribeAsync(string identity, string? planHandle, CancellationToken ct)
    {
        var handle = RequireHandle(planHandle);
        await RequireOfferedAsync(p => string.Equals(p.Handle, handle, StringComparison.Ordinal), $"'{handle}'", ct);
        var site = (await Read<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var customerId = await EnsureCustomerAsync(identity, ct);

        var reference = Guid.NewGuid().ToString("N");
        return await WithLock($"subscribe:{identity}:{handle}", reference, async () =>
        {
            var current = await Read<IReadOnlyList<SubscriptionResponse>, RawError>(() => _client.Customers.ListCustomerSubscriptions(
                new Rq.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
            if (current.Any(c => string.Equals(c.Subscription?.Product?.Handle, handle, StringComparison.Ordinal)
                                 && !EndedStates.Contains(c.Subscription?.State?.Value ?? "")))
                throw new BillingException(409, "You already hold a subscription to this plan; restart it if it is cancelled.");

            try
            {
                var created = await Write<SubscriptionResponse, CreateSubscriptionError>(() => _client.Subscriptions.CreateSubscription(
                    new Rq.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                Reference = reference,
                                PaymentCollectionMethod = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                            }
                        }
                    }, NoRetry, ct), e => ListOrRaw(e, e.TryGetErrorListResponse1(out var l) ? l : null));
                return ToDto(created.Subscription ?? throw new BillingException(502, "Billing provider returned an empty subscription."));
            }
            catch (OutcomeUnknownException)
            {
                // settle: look it up by the reference we sent
                try
                {
                    var found = await _client.Subscriptions.FindSubscription(new Rq.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
                    if (found.Subscription != null) return ToDto(found.Subscription);
                }
                catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    throw new BillingException(502, "The subscription was not created (outcome checked).");
                }
                catch (Exception) { /* second failure: outcome stays unknown */ }
                throw new BillingException(504, "The outcome of the subscription request is unknown; check your subscriptions before retrying.");
            }
        });
    }

    /// <summary>Runs a state-changing write on a subscription the caller owns, under a per-subscription claim.</summary>
    private Task<SubscriptionDto> ChangeAsync(string identity, int id, CancellationToken ct,
        Func<Subscription, Task<SubscriptionDto>> action) =>
        WithLock($"sub:{id}", identity, async () =>
        {
            var sub = await OwnedAsync(identity, id, ct);
            return await action(sub);
        });

    /// <summary>Settles an unknown outcome by re-reading the subscription: applied -> its dto, else a settled error.</summary>
    private async Task<SubscriptionDto> SettleAsync(int id, Func<Subscription, bool> applied, CancellationToken ct)
    {
        try
        {
            var sub = await _client.Subscriptions.ReadSubscription(new Rq.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            if (sub.Subscription != null && applied(sub.Subscription)) return ToDto(sub.Subscription);
        }
        catch (Exception) { throw new BillingException(504, "The outcome of the change is unknown; read the subscription before retrying."); }
        throw new BillingException(502, "The change was not applied (outcome checked).");
    }

    private static string St(Subscription s) => s.State?.Value ?? "";

    public Task<SubscriptionDto> PauseAsync(string identity, int id, CancellationToken ct) =>
        ChangeAsync(identity, id, ct, async sub =>
        {
            if (St(sub) == "on_hold") return ToDto(sub);
            try
            {
                var r = await Write<SubscriptionResponse, PauseSubscriptionError>(() => _client.SubscriptionStatus.PauseSubscription(
                    new Rq.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
                    e => ListOrRaw(e, e.TryGetErrorListResponse1(out var l) ? l : null));
                return ToDto(r.Subscription!);
            }
            catch (OutcomeUnknownException) { return await SettleAsync(id, s => St(s) == "on_hold", ct); }
            catch (BillingException ex) when (ex.FromMaxio && ex.Status == 422)
            {
                var now = await ReadSubAsync(id, ct); // refusal remedy: already on hold -> answer with what is there
                if (St(now) == "on_hold") return ToDto(now);
                throw;
            }
        });

    public Task<SubscriptionDto> ResumeAsync(string identity, int id, CancellationToken ct) =>
        ChangeAsync(identity, id, ct, async sub =>
        {
            if (St(sub) != "on_hold")
                throw new BillingException(409, "Only a paused subscription can be resumed.");
            try
            {
                var r = await Write<SubscriptionResponse, ResumeSubscriptionError>(() => _client.SubscriptionStatus.ResumeSubscription(
                    new Rq.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
                    e => ListOrRaw(e, e.TryGetErrorListResponse1(out var l) ? l : null));
                return ToDto(r.Subscription!);
            }
            catch (OutcomeUnknownException) { return await SettleAsync(id, s => St(s) != "on_hold", ct); }
        });

    public Task<SubscriptionDto> CancelAsync(string identity, int id, CancellationToken ct) =>
        ChangeAsync(identity, id, ct, async sub =>
        {
            if (St(sub) == "canceled") return ToDto(sub);
            try
            {
                var r = await Write<SubscriptionResponse, CancelSubscriptionError>(() => _client.SubscriptionStatus.CancelSubscription(
                    new Rq.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
                    e => e.TryGetRawError(out var raw) ? Safe(raw) : null);
                return ToDto(r.Subscription!);
            }
            catch (OutcomeUnknownException) { return await SettleAsync(id, s => St(s) == "canceled", ct); }
            catch (BillingException ex) when (ex.FromMaxio && ex.Status == 422)
            {
                var now = await ReadSubAsync(id, ct); // remedy: already cancelled
                if (St(now) == "canceled") return ToDto(now);
                throw;
            }
        });

    public Task<SubscriptionDto> RestartAsync(string identity, int id, CancellationToken ct) =>
        ChangeAsync(identity, id, ct, async sub =>
        {
            var state = St(sub);
            if (state is "active" or "trialing" && sub.CanceledAt == null) return ToDto(sub);
            if (state is not ("canceled" or "unpaid" or "trial_ended"))
                throw new BillingException(409, $"A subscription in state '{state}' cannot be restarted.");
            try
            {
                var r = await Write<SubscriptionResponse, ReactivateSubscriptionError>(() => _client.SubscriptionStatus.ReactivateSubscription(
                    new Rq.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, NoRetry, ct),
                    e => ListOrRaw(e, e.TryGetErrorListResponse1(out var l) ? l : null));
                return ToDto(r.Subscription!);
            }
            catch (OutcomeUnknownException) { return await SettleAsync(id, s => St(s) is "active" or "trialing", ct); }
            catch (BillingException ex) when (ex.FromMaxio && ex.Status == 422)
            {
                var now = await ReadSubAsync(id, ct); // remedy: already running
                if (St(now) is "active" or "trialing") return ToDto(now);
                throw;
            }
        });

    public Task<SubscriptionDto> SwitchAsync(string identity, int id, string? planHandle, CancellationToken ct)
    {
        var handle = RequireHandle(planHandle);
        return ChangeAsync(identity, id, ct, async sub =>
        {
            await RequireOfferedAsync(p => string.Equals(p.Handle, handle, StringComparison.Ordinal), $"'{handle}'", ct);
            if (sub.Product?.Handle == handle) return ToDto(sub);
            var state = St(sub);
            if (state is not ("active" or "trialing" or "canceled"))
                throw new BillingException(409, $"A subscription in state '{state}' cannot be switched.");

            async Task<SubscriptionDto> UpdateProduct()
            {
                var r = await Write<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                    new Rq.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                    }, NoRetry, ct), e => ListOrRaw(e, e.TryGetErrorListResponse1(out var l) ? l : null));
                return ToDto(r.Subscription!);
            }

            async Task<SubscriptionDto> Migrate()
            {
                var r = await Write<SubscriptionResponse, MigrateSubscriptionProductError>(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new Rq.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true }
                        }
                    }, NoRetry, ct), e => ListOrRaw(e, e.TryGetErrorListResponse1(out var l) ? l : null));
                return ToDto(r.Subscription!);
            }

            SubscriptionDto dto;
            try
            {
                if (state == "canceled")
                    dto = await UpdateProduct(); // never reactivates (and never charges) a cancelled subscription
                else
                {
                    try { dto = await Migrate(); }
                    catch (BillingException ex) when (ex.FromMaxio && ex.Status == 422)
                    {
                        var now = await ReadSubAsync(id, ct);
                        if (now.Product?.Handle == handle) return ToDto(now); // already on the plan
                        if (St(now) is "canceled" or "active" or "trialing")
                            dto = await UpdateProduct(); // remedy: not eligible for prorated migration / state changed
                        else throw;
                    }
                }
            }
            catch (OutcomeUnknownException) { return await SettleAsync(id, s => s.Product?.Handle == handle, ct); }

            if (dto.PlanHandle != handle)
            {
                var again = await ReadSubAsync(id, ct);
                if (again.Product?.Handle != handle) throw new BillingException(502, "Maxio did not put the subscription on the requested plan.");
                return ToDto(again);
            }
            return dto;
        });
    }

    // ---------------------------------------------------------------- usage

    public async Task<(List<ComponentUsage> Components, bool Truncated)> UsageForDayAsync(string identity, int id, DateOnly day, CancellationToken ct)
    {
        var sub = await OwnedAsync(identity, id, ct);
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var until = since.AddDays(1);

        var comps = await Read<IReadOnlyList<SubscriptionComponentResponse>, RawError>(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Rq.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent).ToList();

        var result = new List<ComponentUsage>();
        var truncated = false;
        foreach (var comp in metered)
        {
            var rows = new List<UsageRow>();
            for (var page = 1; page <= MaxPages; page++)
            {
                var p = page;
                var batch = await Read<IReadOnlyList<UsageResponse>, RawError>(() => _client.SubscriptionComponents.ListUsages(
                    new Rq.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = comp!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = PerPage,
                    }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.ToOffset(offset).DateTime) != day) continue;
                    rows.Add(new UsageRow(u.Id, u.Memo, QuantityOf(u.Quantity), u.CreatedAt));
                }
                if (batch.Count < PerPage) break;
                if (page == MaxPages) truncated = true;
            }
            result.Add(new ComponentUsage(comp!.ComponentId!.Value, comp.Name, comp.UnitName, rows));
        }
        return (result, truncated);
    }

    private static decimal? QuantityOf(Quantity1? q)
    {
        if (q == null) return null;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    // ---------------------------------------------------------------- staff: plans

    public static string Slug(string s)
    {
        var chars = s.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray();
        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private async Task<int?> FindFamilyAsync(string handle, string brand, CancellationToken ct)
    {
        var fams = await Read<IReadOnlyList<ProductFamilyResponse>, RawError>(() => _client.ProductFamilies.ListProductFamilies(
            new Rq.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
        return fams.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f != null && (string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase)
                                               || string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase)))?.Id;
    }

    public async Task<PlanDto> CreatePlanAsync(IReadOnlyList<CatalogBrand> brands, string? name, decimal? price, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (price is null or < 0 || decimal.Round(price.Value, 2) != price.Value)
            throw new BillingException(422, "The monthly price must be zero or more with at most two decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "A brand is required.");
        var catalogBrand = brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(422, $"'{brand}' is not a brand in the catalog.");
        var cents = (long)decimal.Round(price.Value * 100m);

        var brandSlug = Slug(catalogBrand.Brand);
        var nameSlug = Slug(name);
        var handle = $"{brandSlug}-{nameSlug}";
        if (nameSlug.Length == 0 || handle.Length > 100) throw new BillingException(422, "The plan name does not make a usable handle.");

        var familyId = await FindFamilyAsync(brandSlug, catalogBrand.Brand, ct) ?? await CreateFamilyAsync(catalogBrand.Brand, brandSlug, ct);

        return await WithLock($"plan:{handle}", handle, async () =>
        {
            try
            {
                var r = await Write<ProductResponse, CreateProductError>(() => _client.Products.CreateProduct(
                    new Rq.Products.CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Description = $"{catalogBrand.Brand} - {name.Trim()}",
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                Handle = handle,
                            }
                        }
                    }, NoRetry, ct), e => ListOrRaw(e, e.TryGetErrorListResponse1(out var l) ? l : null));
                return ToPlan(r.Product);
            }
            catch (OutcomeUnknownException)
            {
                var found = await FindProductByHandleAsync(handle, ct);
                if (found != null) return ToPlan(found);
                throw new BillingException(502, "The plan was not created (outcome checked).");
            }
            catch (BillingException ex) when (ex.FromMaxio && ex.Status == 422)
            {
                var found = await FindProductByHandleAsync(handle, ct);
                if (found != null)
                    throw new BillingException(409, $"A plan '{found.Name}' already exists for this brand.");
                throw;
            }
        });
    }

    private async Task<int> CreateFamilyAsync(string brand, string handle, CancellationToken ct)
    {
        try
        {
            return await WithLock($"family:{handle}", handle, async () =>
            {
                try
                {
                    var r = await Write<ProductFamilyResponse, CreateProductFamilyError>(() => _client.ProductFamilies.CreateProductFamily(
                        new Rq.ProductFamilies.CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand, Handle = handle } }
                        }, NoRetry, ct), e => ListOrRaw(e, e.TryGetErrorListResponse1(out var l) ? l : null));
                    return r.ProductFamily?.Id ?? throw new BillingException(502, "Billing provider returned a family without an id.");
                }
                catch (OutcomeUnknownException)
                {
                    return await FindFamilyAsync(handle, brand, ct) ?? throw new BillingException(502, "The brand family was not created (outcome checked).");
                }
                catch (BillingException ex) when (ex.FromMaxio && ex.Status == 422)
                {
                    return await FindFamilyAsync(handle, brand, ct) ?? throw new BillingException(ex.Status, ex.Message, true); // remedy: made by another request
                }
            });
        }
        catch (BillingException ex) when (!ex.FromMaxio && ex.Status == 409)
        {
            return await FindFamilyAsync(handle, brand, ct) ?? throw new BillingException(ex.Status, ex.Message, true);
        }
    }

    private async Task<Product?> FindProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProductByHandle(new Rq.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
        catch (Exception ex) when (ex is not BillingException)
        {
            return await Read<Product?, RawError>(() => throw ex);
        }
    }

    // ---------------------------------------------------------------- staff: currency prices

    public async Task<object> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "A currency is required.");
        currency = currency.Trim().ToUpperInvariant();
        if (price is null or < 0) throw new BillingException(422, "A price of zero or more is required.");
        if (price.Value != decimal.Truncate(price.Value))
            throw new BillingException(422, "Fractional prices are not supported; send a whole amount.");
        var cur = currency;
        var amount = price.Value;

        await RequireOfferedAsync(p => p.Id == planId, $"Plan {planId}", ct);
        var site = (await Read<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (string.Equals(site?.Currency, cur, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{cur} is the plan's own currency; price it through the plan.");
        if (site?.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(cur, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{cur} is not a currency enabled on the billing site.");

        var product = (await Read<ProductResponse, RawError>(() => _client.Products.ReadProduct(
            new Rq.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");

        return await WithLock($"currency:{planId}:{cur}", null, async () =>
        {
            async Task<CurrencyPrice?> Existing()
            {
                var pp = await Read<ProductPricePointResponse, RawError>(() => _client.ProductPricePoints.ReadProductPricePoint(
                    new Rq.ProductPricePoints.ReadProductPricePointRequest { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: ct));
                return pp.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));
            }

            object Shape(CurrencyPrice? c) => new { PlanId = planId, Currency = cur, Price = c?.Price ?? (double)amount };

            async Task<object> Update(CurrencyPrice existing)
            {
                var u = await Write<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                    new Rq.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id!.Value, Price = (double)amount }] }
                    }, NoRetry, ct), e => e.TryGetRawError(out var raw) ? Safe(raw) : null);
                return Shape(u.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase)));
            }

            try
            {
                var existing = await Existing();
                if (existing?.Id != null) return await Update(existing);
                try
                {
                    var r = await Write<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new Rq.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = [new CreateProductCurrencyPrice { Currency = cur, Price = (int)amount, Role = CurrencyPriceRole.Baseline }]
                            }
                        }, NoRetry, ct), e => e.TryGetRawError(out var raw) ? Safe(raw) : null);
                    return Shape(r.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase)));
                }
                catch (BillingException ex) when (ex.FromMaxio && ex.Status == 422)
                {
                    var now = await Existing(); // remedy: the price already exists -> update it
                    if (now?.Id != null) return await Update(now);
                    throw;
                }
            }
            catch (OutcomeUnknownException)
            {
                var now = await Existing();
                if (now != null) return Shape(now);
                throw new BillingException(502, "The currency price was not saved (outcome checked).");
            }
        });
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly? date, CancellationToken ct)
    {
        if (date is null) throw new BillingException(400, "A date is required.");
        var wanted = date.Value;
        var sub = await ReadSubAsync(id, ct);
        var state = St(sub);
        if (state is not ("active" or "trialing" or "past_due"))
            throw new BillingException(409, $"A subscription in state '{state}' is not billed, so it has no next billing date to set.");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (wanted <= today) throw new BillingException(422, "The next billing date must be in the future.");
        var at = new DateTimeOffset(wanted.ToDateTime(new TimeOnly(12, 0)), offset);

        bool Applied(Subscription s) => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.ToOffset(offset).DateTime) == wanted;

        return await WithLock($"sub:{id}", "staff", async () =>
        {
            try
            {
                await Write<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                    new Rq.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                    }, NoRetry, ct), e => ListOrRaw(e, e.TryGetErrorListResponse1(out var l) ? l : null));
            }
            catch (OutcomeUnknownException) { return await SettleAsync(id, Applied, ct); }
            var after = await ReadSubAsync(id, ct);
            if (!Applied(after)) throw new BillingException(502, "Maxio did not move the next billing date to the requested day.");
            return ToDto(after);
        });
    }
}
