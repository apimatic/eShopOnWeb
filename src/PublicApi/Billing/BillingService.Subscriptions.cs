using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class BillingService
{
    private static bool Is(SubscriptionState? state, SubscriptionState other) => state is not null && state == other;

    private static bool IsLive(SubscriptionState? s) => s is not null &&
        !(s == SubscriptionState.Canceled || s == SubscriptionState.Expired || s == SubscriptionState.FailedToCreate);

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents is null)
            throw new BillingException(502, "The billing system did not report the subscription balance.");
        return new SubscriptionDto(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.State?.Value, s.BalanceInCents.Value <= 0,
            s.BalanceInCents.Value, s.NextAssessmentAt, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await Call<SubscriptionResponse, RawError>(
            () => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    /// <summary>Reads a subscription and requires it to belong to the caller; anything else is a 404 (existence is not leaked).</summary>
    private async Task<Subscription> LoadOwned(string userName, int id, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSub(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw NotFound(); }
        var customer = await FindCustomer(userName, ct);
        if (customer?.Id is null || sub.Customer?.Id != customer.Id) throw NotFound();
        return sub;

        static BillingException NotFound() => new(404, "Subscription not found.");
    }

    public async Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken ct)
    {
        using var cts = Budget(ct);
        ct = cts.Token;
        var plan = await RequireOfferedPlan(planHandle, ct);
        var customer = await EnsureCustomer(userName, ct);
        var customerId = customer.Id ?? throw new BillingException(502, "The billing system returned a customer without an id.");

        var existing = await Call<IReadOnlyList<SubscriptionResponse>, RawError>(
            () => _client.Customers.ListCustomerSubscriptions(new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        if (existing.Any(s => s.Subscription is { } x && x.Product?.Handle == plan.Handle && IsLive(x.State)))
            throw new BillingException(409, $"You already have a subscription to plan '{plan.Handle}'.");

        var site = await Call<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: ct));
        // No card details are taken: use an invoiced collection method the site supports.
        var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var key = $"sub:{userName}:{plan.Handle}";
        var reference = Guid.NewGuid().ToString("N");
        if (!await TryClaim(key, reference))
            throw new BillingException(409, "A subscription request for this plan is already in progress.");
        try
        {
            var body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = method,
                    Reference = reference,
                },
            };
            var created = await Call<SubscriptionResponse, CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest { Body = body }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? ListDetail(l) : null,
                async () => await _client.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct));
            return await Confirm(created, created.Subscription?.Id ?? 0, ct);
        }
        finally
        {
            await Release(key);
        }
    }

    public async Task<SubscriptionDto> Get(string userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        return ToDto(await LoadOwned(userName, id, cts.Token));
    }

    public async Task<SubscriptionDto> Pause(string userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        ct = cts.Token;
        var sub = await LoadOwned(userName, id, ct);
        if (!(Is(sub.State, SubscriptionState.Active) || Is(sub.State, SubscriptionState.Trialing)))
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' cannot be paused.");
        var r = await Call<SubscriptionResponse, PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? ListDetail(l) : null,
            async () => ExpectState(await ReadSub(id, ct), SubscriptionState.OnHold));
        return await Confirm(r, id, ct);
    }

    public async Task<SubscriptionDto> Resume(string userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        ct = cts.Token;
        var sub = await LoadOwned(userName, id, ct);
        if (!(Is(sub.State, SubscriptionState.OnHold) || Is(sub.State, SubscriptionState.Paused)))
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' is not paused.");
        var r = await Call<SubscriptionResponse, ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? ListDetail(l) : null,
            async () => NotState(await ReadSub(id, ct), SubscriptionState.OnHold));
        return await Confirm(r, id, ct);
    }

    public async Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        ct = cts.Token;
        var sub = await LoadOwned(userName, id, ct);
        if (Is(sub.State, SubscriptionState.Canceled))
            throw new BillingException(409, "The subscription is already canceled.");
        var r = await Call<SubscriptionResponse, CancelSubscriptionError>(
            () => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetCancelSubscriptionErrorResponse(out var c) ? c.ToString() : null,
            async () => ExpectState(await ReadSub(id, ct), SubscriptionState.Canceled));
        return await Confirm(r, id, ct);
    }

    public async Task<SubscriptionDto> Restart(string userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        ct = cts.Token;
        var sub = await LoadOwned(userName, id, ct);
        if (!(Is(sub.State, SubscriptionState.Canceled) || Is(sub.State, SubscriptionState.Unpaid) || Is(sub.State, SubscriptionState.TrialEnded)))
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' cannot be restarted; only canceled subscriptions can.");
        var r = await Call<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? ListDetail(l) : null,
            async () => NotState(await ReadSub(id, ct), SubscriptionState.Canceled));
        return await Confirm(r, id, ct);
    }

    public async Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken ct)
    {
        using var cts = Budget(ct);
        ct = cts.Token;
        var plan = await RequireOfferedPlan(planHandle, ct);
        var sub = await LoadOwned(userName, id, ct);
        if (sub.Product?.Handle == plan.Handle)
            throw new BillingException(409, $"The subscription is already on plan '{plan.Handle}'.");

        async Task<SubscriptionResponse?> OnPlan() =>
            (await ReadSub(id, ct)) is { } s && s.Product?.Handle == plan.Handle ? new SubscriptionResponse { Subscription = s } : null;

        if (Is(sub.State, SubscriptionState.Active) || Is(sub.State, SubscriptionState.Trialing))
        {
            var body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle } };
            await Call<SubscriptionResponse, MigrateSubscriptionProductError>(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest { SubscriptionId = id, Body = body }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? ListDetail(l) : null, OnPlan);
        }
        else
        {
            // Not active (canceled, on hold, past due, ...): change the product in place, without reactivating.
            var body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } };
            await Call<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest { SubscriptionId = id, Body = body }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? ListDetail(l) : null, OnPlan);
        }

        var after = await ReadSub(id, ct);
        if (after.Product?.Handle != plan.Handle)
            throw new BillingException(502, "The billing system did not move the subscription to the requested plan.");
        return ToDto(after);
    }

    private static SubscriptionResponse? ExpectState(Subscription s, SubscriptionState want) =>
        Is(s.State, want) ? new SubscriptionResponse { Subscription = s } : null;

    private static SubscriptionResponse? NotState(Subscription s, SubscriptionState not) =>
        Is(s.State, not) ? null : new SubscriptionResponse { Subscription = s };

    /// <summary>Write responses carry the subscription; the balance is re-read when it is missing.</summary>
    private async Task<SubscriptionDto> Confirm(SubscriptionResponse r, int id, CancellationToken ct)
    {
        var s = r.Subscription;
        if (s?.BalanceInCents is null) s = await ReadSub(s?.Id ?? id, ct);
        return ToDto(s);
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDto> Usage(string userName, int id, string? date, CancellationToken ct)
    {
        using var cts = Budget(ct);
        ct = cts.Token;
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");
        var sub = await LoadOwned(userName, id, ct);

        // The site's UTC offset is the offset Maxio stamps on its timestamps.
        var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var until = since.AddDays(1);

        var comps = await Call<IReadOnlyList<SubscriptionComponentResponse>, RawError>(
            () => _client.SubscriptionComponents.ListSubscriptionComponents(new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component)
            .Where(c => c is { ComponentId: not null } && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt is null)
            .ToList();

        var result = new List<ComponentUsageDto>();
        foreach (var c in metered)
        {
            var cid = c!.ComponentId!.Value;
            var records = new List<Usage>();
            var complete = false;
            for (var page = 1; page <= MaxPages && !complete; page++)
            {
                var p = page;
                var items = await Call<IReadOnlyList<UsageResponse>, RawError>(
                    () => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = cid,
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = PageSize,
                    }, cancellationToken: ct));
                records.AddRange(items.Select(i => i.Usage).Where(u => u is not null)!);
                complete = items.Count < PageSize;
            }
            if (!complete) throw new BillingException(502, "Too much usage to list for that day.");

            var onDay = records
                .Where(u => u.CreatedAt is { } t && DateOnly.FromDateTime(t.ToOffset(offset).DateTime) == day)
                .Select(u => new UsageRecordDto(u.Id, u.CreatedAt, QuantityOf(u), u.Memo))
                .ToList();
            result.Add(new ComponentUsageDto(cid, c.ComponentHandle, c.Name, c.UnitName, onDay.Sum(r => r.Quantity), onDay));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }
}
