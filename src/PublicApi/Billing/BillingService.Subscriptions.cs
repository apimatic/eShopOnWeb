using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class BillingService
{
    // ------------------------------------------------------------------ subscriptions: read + ownership

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var res = await RunRaw(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return res.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    /// <summary>The subscription, only when it belongs to the caller (and is on a plan this app offers); else 404.</summary>
    private async Task<Subscription> ReadOwned(int id, string user, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSub(id, ct); }
        catch (BillingException e) when (IsNotFound(e)) { throw new BillingException(404, "Subscription not found."); }

        var ownedByCaller = string.Equals(sub.Customer?.Reference, Normalize(user), StringComparison.Ordinal);
        if (!ownedByCaller || BrandIdOfFamily(sub.Product?.ProductFamily?.Handle) is null)
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.Id is null) throw new BillingException(502, "Maxio returned a subscription without an id.");
        // paid = the shopper owes nothing. An unknown balance is never reported as paid.
        if (s.BalanceInCents is null) throw new BillingException(502, "Maxio did not report this subscription's balance.");
        return new SubscriptionDto(s.Id.Value, s.State?.Value ?? "unknown", s.Product?.Handle ?? "", s.Product?.Name ?? "",
            s.BalanceInCents.Value <= 0, s.BalanceInCents.Value, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    private static bool Is(Subscription s, params SubscriptionState[] states) => s.State is not null && states.Any(x => s.State == x);

    public Task<SubscriptionDto> GetSubscription(int id, string user, CancellationToken ct) =>
        Bounded(ct, async t => ToDto(await ReadOwned(id, user, t)));

    // ------------------------------------------------------------------ F2 subscribe

    public Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct) =>
        Bounded(ct, async t =>
        {
            var plan = await RequireOfferedPlan(planHandle, t);
            var customerId = await EnsureCustomer(user, t);
            var site = await RunRaw(() => _client.Sites.ReadSite(cancellationToken: t));
            // No card is given or invented: collection is by remittance (relationship invoicing) or invoice.
            var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var key = $"subscribe:{Normalize(user)}:{plan.Handle}";
            return await Claimed(key, t, keep: true,
                work: async () =>
                {
                    var reference = $"eshop-{Guid.NewGuid():N}";
                    async Task<SubscriptionResponse?> Settle()
                    {
                        try { return await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t); }
                        catch (ApiException<FindSubscriptionError>) { return null; }
                    }
                    var created = await Run<SubscriptionResponse, CreateSubscriptionError>(
                        () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    PaymentCollectionMethod = method,
                                    Reference = reference,
                                },
                            },
                        }, cancellationToken: t),
                        e => e.TryGetErrorListResponse1(out var b) ? b : null, Settle);
                    var sub = created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
                    var dto = ToDto(sub);
                    _log.LogInformation("Subscribed {User} to {Plan} as {Id}", user, plan.Handle, dto.SubscriptionId);
                    return (dto, dto.SubscriptionId.ToString(CultureInfo.InvariantCulture));
                },
                fromResult: async r =>
                {
                    // The first request's subscription is the answer, unless it has since ended (then a new one is allowed).
                    var existing = await ReadSub(int.Parse(r, CultureInfo.InvariantCulture), t);
                    return Is(existing, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate)
                        ? default! : ToDto(existing);
                });
        });

    // ------------------------------------------------------------------ F4/F5 transitions

    private static void Conflict(string what) => throw new BillingException(409, what);

    public Task<SubscriptionDto> Pause(int id, string user, CancellationToken ct) =>
        Transition(id, user, "pause", ct, async (sub, t) =>
        {
            if (Is(sub, SubscriptionState.OnHold, SubscriptionState.Paused)) return sub; // already paused: same success
            if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.SoftFailure, SubscriptionState.PastDue))
                Conflict($"A subscription in state '{sub.State?.Value}' cannot be paused.");
            var res = await Run<SubscriptionResponse, PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? b : null, SettleRead(id, t));
            return res.Subscription!;
        });

    public Task<SubscriptionDto> Resume(int id, string user, CancellationToken ct) =>
        Transition(id, user, "resume", ct, async (sub, t) =>
        {
            if (Is(sub, SubscriptionState.Active, SubscriptionState.Trialing)) return sub; // already running
            if (!Is(sub, SubscriptionState.OnHold, SubscriptionState.Paused))
                Conflict($"A subscription in state '{sub.State?.Value}' cannot be resumed.");
            var res = await Run<SubscriptionResponse, ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? b : null, SettleRead(id, t));
            return res.Subscription!;
        });

    public Task<SubscriptionDto> Cancel(int id, string user, CancellationToken ct) =>
        Transition(id, user, "cancel", ct, async (sub, t) =>
        {
            if (Is(sub, SubscriptionState.Canceled)) return sub; // already canceled: same success
            if (Is(sub, SubscriptionState.Expired, SubscriptionState.FailedToCreate, SubscriptionState.Pending, SubscriptionState.AwaitingSignup))
                Conflict($"A subscription in state '{sub.State?.Value}' cannot be canceled.");
            var res = await Run<SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? b : null, SettleRead(id, t));
            return res.Subscription!;
        });

    public Task<SubscriptionDto> Restart(int id, string user, CancellationToken ct) =>
        Transition(id, user, "restart", ct, async (sub, t) =>
        {
            if (Is(sub, SubscriptionState.Active, SubscriptionState.Trialing)) return sub; // already running
            if (!Is(sub, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
                Conflict($"A subscription in state '{sub.State?.Value}' cannot be restarted.");
            // PreserveBalance: a restart must not silently write off what the shopper owes.
            var res = await Run<SubscriptionResponse, ReactivateSubscriptionError>(
                () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = true },
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? b : null, SettleRead(id, t));
            return res.Subscription!;
        });

    /// <summary>F6: switch plan, whatever state the subscription is in (a canceled one included).</summary>
    public Task<SubscriptionDto> Switch(int id, string user, string? planHandle, CancellationToken ct) =>
        Bounded(ct, async t =>
        {
            var plan = await RequireOfferedPlan(planHandle, t);
            return await TransitionCore(id, user, $"switch:{plan.Handle}", t, async (sub, t2) =>
            {
                if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal)) return sub; // already on it
                SubscriptionResponse res;
                if (Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
                {
                    res = await Run<SubscriptionResponse, MigrateSubscriptionProductError>(
                        () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true },
                            },
                        }, cancellationToken: t2),
                        e => e.TryGetErrorListResponse1(out var b) ? b : null, SettleRead(id, t2));
                }
                else if (Is(sub, SubscriptionState.Canceled, SubscriptionState.OnHold, SubscriptionState.Paused,
                             SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure,
                             SubscriptionState.TrialEnded, SubscriptionState.Suspended))
                {
                    res = await Run<SubscriptionResponse, UpdateSubscriptionError>(
                        () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                        }, cancellationToken: t2),
                        e => e.TryGetErrorListResponse1(out var b) ? b : null, SettleRead(id, t2));
                }
                else
                {
                    throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' cannot be switched.");
                }

                var after = res.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
                if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                    after = await ReadSub(id, t2); // the response may predate the change
                if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                    throw new BillingException(502, $"Maxio did not move the subscription to plan '{plan.Handle}'.");
                return after;
            });
        });

    private Func<Task<SubscriptionResponse?>> SettleRead(int id, CancellationToken t) =>
        async () => new SubscriptionResponse { Subscription = await ReadSub(id, t) };

    private Task<SubscriptionDto> Transition(int id, string user, string op, CancellationToken ct,
        Func<Subscription, CancellationToken, Task<Subscription>> act) =>
        Bounded(ct, t => TransitionCore(id, user, op, t, act));

    private async Task<SubscriptionDto> TransitionCore(int id, string user, string op, CancellationToken t,
        Func<Subscription, CancellationToken, Task<Subscription>> act)
    {
        // Ownership first, before any write.
        await ReadOwned(id, user, t);
        return await Claimed($"{op}:{id}", t, keep: false,
            work: async () =>
            {
                var current = await ReadOwned(id, user, t); // re-read inside the claim: state may have moved
                var after = await act(current, t);
                if (ReferenceEquals(after, current)) return (ToDto(after), "unchanged");
                var fresh = await ReadOwned(id, user, t);   // authoritative state and balance
                _log.LogInformation("Subscription {Id}: {Op} -> {State}", id, op, fresh.State?.Value);
                return (ToDto(fresh), "done");
            },
            fromResult: _ => Task.FromResult<SubscriptionDto>(null!));
    }

    // ------------------------------------------------------------------ F7 usage for a day

    public Task<UsageDayDto> UsageForDay(int id, string user, string? date, CancellationToken ct) =>
        Bounded(ct, async t =>
        {
            if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "The 'date' query parameter must be a date formatted YYYY-MM-DD.");
            var sub = await ReadOwned(id, user, t);

            // "A day" is a day of the site's calendar: midnight to the next midnight at the site's offset.
            var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
            var from = new DateTimeOffset(day, offset);
            var until = from.AddDays(1);

            var comps = await RunRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));
            var metered = comps.Select(c => c.Component)
                .Where(c => c is not null && c.ComponentId is not null && c.ArchivedAt is null && c.Kind == ComponentKind.MeteredComponent)
                .ToList();

            var result = new List<UsageComponentDto>();
            var truncated = false;
            foreach (var c in metered)
            {
                decimal total = 0;
                var count = 0;
                var page = 1;
                while (true)
                {
                    var usages = await RunRaw(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = from,
                        UntilDate = until, // the upper bound is inclusive; records at the next midnight are dropped below
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: t));

                    foreach (var u in usages.Select(x => x.Usage))
                    {
                        if (u.CreatedAt is null || u.CreatedAt < from || u.CreatedAt >= until) continue;
                        count++;
                        total += QuantityOf(u);
                    }
                    if (usages.Count < PerPage) break;
                    if (++page > MaxPages) { truncated = true; break; }
                }
                result.Add(new UsageComponentDto(c!.ComponentId!.Value, c.Name, c.UnitName, total, count));
            }
            return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
        });

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "Maxio reported a usage quantity this app cannot read.");
    }
}
