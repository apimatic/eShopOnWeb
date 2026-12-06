using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class MaxioBillingService
{
    private static bool Is(Subscription s, params SubscriptionState[] states) =>
        s.State is not null && states.Any(x => s.State == x);

    /// <summary>
    /// Owner check, then the write. A refusal is met by re-reading: when the work is already done the
    /// answer is what the re-read found; otherwise the refusal reaches the caller.
    /// </summary>
    private async Task<SubscriptionDto> StatusWrite(
        string buyer, int id, Func<Subscription, bool> alreadyDone, Func<Subscription, BillingException?> blocked,
        Func<CancellationToken, Task<SubscriptionResponse>> write, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var token = cts.Token;
        var before = await LoadOwned(id, buyer, token);
        if (blocked(before) is { } stop) throw stop;
        try
        {
            var resp = await write(token);
            return await ToDto(resp.Subscription, token);
        }
        catch (MaxioRefusal r)
        {
            var now = await ReadSub(id, token);
            if (alreadyDone(now)) return await ToDto(now, token);
            if (blocked(now) is { } stop2) throw stop2;
            throw ToBilling(r);
        }
        catch (MaxioUnknownOutcome u)
        {
            var now = await ReadSub(id, token);
            if (alreadyDone(now)) return await ToDto(now, token);
            throw Unknown("The change", u);
        }
    }

    public Task<SubscriptionDto> Pause(string buyer, int id, CancellationToken ct) => StatusWrite(buyer, id,
        s => Is(s, SubscriptionState.OnHold),
        s => Is(s, SubscriptionState.Canceled, SubscriptionState.Expired) ? new BillingException(409, "A cancelled subscription cannot be paused; restart it first.") : null,
        t => Call<SubscriptionResponse, PauseSubscriptionError>(() => _maxio.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, t), e => ErrList(e.TryGetErrorListResponse1(out var v), v, e)), ct);

    public Task<SubscriptionDto> Resume(string buyer, int id, CancellationToken ct) => StatusWrite(buyer, id,
        s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing),
        s => Is(s, SubscriptionState.Canceled, SubscriptionState.Expired) ? new BillingException(409, "A cancelled subscription cannot be resumed; restart it instead.") : null,
        t => ResumeCall(id, t), ct);

    private Task<SubscriptionResponse> ResumeCall(int id, CancellationToken t) =>
        Call<SubscriptionResponse, ResumeSubscriptionError>(() => _maxio.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t), e => ErrList(e.TryGetErrorListResponse1(out var v), v, e));

    public Task<SubscriptionDto> Cancel(string buyer, int id, CancellationToken ct) => StatusWrite(buyer, id,
        s => Is(s, SubscriptionState.Canceled),
        _ => null,
        t => Call<SubscriptionResponse, CancelSubscriptionError>(() => _maxio.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = id, Body = new CancellationRequest { Subscription = new CancellationOptions() } },
            NoRetry, t), e => e.TryGetCancelSubscriptionErrorResponse(out var v) ? DescribeAny(v) : TypedReason(e)), ct);

    public Task<SubscriptionDto> Restart(string buyer, int id, CancellationToken ct) => StatusWrite(buyer, id,
        s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing),
        s => Is(s, SubscriptionState.OnHold) ? new BillingException(409, "The subscription is paused; resume it instead.") : null,
        t => ReactivateCall(id, t), ct);

    private Task<SubscriptionResponse> ReactivateCall(int id, CancellationToken t) =>
        Call<SubscriptionResponse, ReactivateSubscriptionError>(() => _maxio.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, NoRetry, t), e => ErrList(e.TryGetErrorListResponse1(out var v), v, e));

    // ---------------------------------------------------------------- switch plan

    public async Task<SubscriptionDto> Switch(string buyer, int id, string? planHandle, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var token = cts.Token;
        var plan = await RequirePlanByHandle(planHandle, token);
        var sub = await LoadOwned(id, buyer, token);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");

        var key = $"switch:{id}";
        await TakeClaim(key, plan.Handle, "A plan switch is already in progress for this subscription.", token);
        try
        {
            var oldKey = $"sub:{buyer}:{sub.Product?.Handle}";
            SubscriptionResponse resp;
            try
            {
                resp = await MigrateCall(id, plan.Handle, token);
            }
            catch (MaxioRefusal r)
            {
                var now = await ReadSub(id, token);
                if (string.Equals(now.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                    return await ToDto(now, token);
                // the subscription is in a state the migration does not accept: bring it into one, then send once more
                if (Is(now, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded, SubscriptionState.Expired))
                    await ReactivateCall(id, token);
                else if (Is(now, SubscriptionState.OnHold))
                    await ResumeCall(id, token);
                else throw ToBilling(r);
                resp = await MigrateCall(id, plan.Handle, token);
            }
            catch (MaxioUnknownOutcome u)
            {
                var now = await ReadSub(id, token);
                if (!string.Equals(now.Product?.Handle, plan.Handle, StringComparison.Ordinal)) throw Unknown("Switching the plan", u);
                resp = new SubscriptionResponse { Subscription = now };
            }

            await MoveSubscribeClaim(buyer, oldKey, $"sub:{buyer}:{plan.Handle}");
            return await ToDto(resp.Subscription, token);
        }
        catch (MaxioRefusal r) { throw ToBilling(r); }
        catch (MaxioUnknownOutcome u) { throw Unknown("Switching the plan", u); }
        finally { await ReleaseClaim(key); }
    }

    private Task<SubscriptionResponse> MigrateCall(int id, string handle, CancellationToken t) =>
        Call<SubscriptionResponse, MigrateSubscriptionProductError>(() => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(
            new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = handle }
                }
            }, NoRetry, t), e => ErrList(e.TryGetErrorListResponse1(out var v), v, e));

    private async Task MoveSubscribeClaim(string buyer, string oldKey, string newKey)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var old = await _db.BillingClaims.FindAsync(oldKey);
            if (old is null) return;
            _db.BillingClaims.Remove(old);
            if (await _db.BillingClaims.FindAsync(newKey) is null) _db.BillingClaims.Add(new BillingClaim(newKey, old.ExternalRef));
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) { _log.LogError(ex, "Could not move subscribe claim for {Buyer}", buyer); }
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDayDto> UsageForDay(string buyer, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "The date query parameter must be a real date as YYYY-MM-DD.");
        using var cts = Budget(ct);
        var token = cts.Token;
        await LoadOwned(id, buyer, token);

        var partial = false;
        var result = new List<ComponentUsageDto>();
        try
        {
            var comps = await CallRaw(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));
            // the window is widened by a day each side so the bounds' inclusivity and the site's time zone
            // cannot hide a usage; the day itself is picked from each usage's own timestamp
            var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            foreach (var cr in comps)
            {
                var c = cr.Component;
                if (c.ComponentId is null || c.ArchivedAt is not null || c.Kind != ComponentKind.MeteredComponent) continue;
                var entries = new List<UsageEntryDto>();
                for (var page = 1; ; page++)
                {
                    if (page > MaxUsagePages) { partial = true; break; }
                    var usages = await CallRaw(() => _maxio.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(c.ComponentId.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = 200
                    }, cancellationToken: token));
                    foreach (var ur in usages)
                    {
                        var u = ur.Usage;
                        if (u.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                        entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, QuantityOf(u.Quantity), u.Memo));
                    }
                    if (usages.Count < 200) break;
                }
                result.Add(new ComponentUsageDto(c.ComponentId.Value, c.Name, entries.Sum(e => e.Quantity), entries));
            }
        }
        catch (MaxioRefusal r) { throw ToBilling(r); }
        catch (MaxioUnknownOutcome u) { throw Unknown("Reading usage", u); }
        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, partial);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q is null) return 0m;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0m;
    }
}
