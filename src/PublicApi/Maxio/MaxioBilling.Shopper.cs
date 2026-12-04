using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public partial class MaxioBilling
{
    // ------------------------------------------------------------------ subscribe

    private async Task<Customer> EnsureCustomer(string caller, CancellationToken ct)
    {
        async Task<Customer?> Find()
        {
            try
            {
                return (await Call(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = caller }, cancellationToken: ct))).Customer;
            }
            catch (MaxioException ex) when (ex.StatusCode == 404) { return null; }
        }

        var existing = await Find();
        if (existing != null) return existing;

        if (!caller.Contains('@'))
            throw new MaxioException(422, "Your account has no email address, which the billing system requires.");
        var local = caller[..caller.IndexOf('@')];
        try
        {
            var created = await Write(
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "eShop customer", Email = caller, Reference = caller }
                    }
                }, cancellationToken: ct),
                async () => (await Find()) is { } c ? new CustomerResponse { Customer = c } : null);
            return created.Customer ?? throw new MaxioException(502, "The billing system did not return the customer.");
        }
        catch (MaxioException ex) when (ex.StatusCode == 422)
        {
            // two requests created the customer at once: reuse the one that won
            return await Find() ?? throw ex;
        }
    }

    public async Task<SubscriptionDto> Subscribe(string caller, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new MaxioException(400, "planHandle is required.");
        var key = $"sub:{caller.ToLowerInvariant()}:{planHandle}";
        if (!await _claims.TryClaimAsync(key))
            throw new MaxioException(409, "A subscription to this plan is already being created for you.");
        try
        {
            var (plan, _) = await ResolveOfferedPlan(planHandle, null, ct);
            var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var customer = await EnsureCustomer(caller, ct);
            var token = Guid.NewGuid().ToString("N");
            SubscriptionResponse created;
            try
            {
                created = await Write(
                    () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customer.Id,
                                PaymentCollectionMethod = method,
                                Reference = token,
                            }
                        }
                    }, cancellationToken: ct),
                    async () =>
                    {
                        try { return await Call(() => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = token }, cancellationToken: ct)); }
                        catch (MaxioException ex) when (ex.StatusCode == 404) { return null; }
                    });
            }
            catch (MaxioException ex) when (ex.StatusCode == 422)
            {
                throw new MaxioException(422, "The billing system refused the subscription: " + ex.Message, ex);
            }
            return ToDto(created.Subscription ?? throw new MaxioException(502, "The billing system did not return the subscription."));
        }
        finally
        {
            await _claims.ReleaseAsync(key);
        }
    }

    // ------------------------------------------------------------------ lifecycle

    private static readonly string[] Live = { "active", "trialing", "on_hold", "past_due", "unpaid", "trial_ended", "awaiting_signup" };

    private static MaxioException Refuse(string action, Subscription s) =>
        new(409, $"Cannot {action} a subscription in state '{State(s)}'.");

    private static SubscriptionDto Dto(SubscriptionResponse r) =>
        ToDto(r.Subscription ?? throw new MaxioException(502, "The billing system did not return the subscription."));

    public async Task<SubscriptionDto> Pause(int id, string caller, CancellationToken ct)
    {
        var s = await LoadOwned(id, caller, ct);
        var st = State(s);
        if (st == "on_hold") return ToDto(s);
        if (st is not ("active" or "trialing")) throw Refuse("pause", s);
        var next = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt;
        if (next != null && next.Value < DateTimeOffset.UtcNow.AddHours(24))
            throw new MaxioException(422, $"A subscription cannot be paused within 24 hours of its next billing date ({next.Value:yyyy-MM-dd}).");
        var r = await Write(
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            async () => await TryReadSub(id, ct) is { } x && State(x) == "on_hold" ? new SubscriptionResponse { Subscription = x } : null);
        return Dto(r);
    }

    public async Task<SubscriptionDto> Resume(int id, string caller, CancellationToken ct)
    {
        var s = await LoadOwned(id, caller, ct);
        var st = State(s);
        if (st is "active" or "trialing") return ToDto(s);
        if (st == "canceled") throw new MaxioException(409, "The subscription is cancelled; restart it instead.");
        if (st != "on_hold") throw Refuse("resume", s);
        var r = await Write(
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            async () => await TryReadSub(id, ct) is { } x && State(x) != "on_hold" ? new SubscriptionResponse { Subscription = x } : null);
        return Dto(r);
    }

    public async Task<SubscriptionDto> Cancel(int id, string caller, CancellationToken ct)
    {
        var s = await LoadOwned(id, caller, ct);
        var st = State(s);
        if (st == "canceled") return ToDto(s);
        if (!Live.Contains(st)) throw Refuse("cancel", s);
        var r = await Write(
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            async () => await TryReadSub(id, ct) is { } x && State(x) == "canceled" ? new SubscriptionResponse { Subscription = x } : null);
        return Dto(r);
    }

    public async Task<SubscriptionDto> Restart(int id, string caller, CancellationToken ct)
    {
        var s = await LoadOwned(id, caller, ct);
        var st = State(s);
        if (st is not ("canceled" or "unpaid" or "trial_ended"))
            throw new MaxioException(409, $"The subscription is '{st}', not cancelled; there is nothing to restart.");
        var r = await Write(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) },
            }, cancellationToken: ct),
            async () => await TryReadSub(id, ct) is { } x && State(x) != st ? new SubscriptionResponse { Subscription = x } : null);
        return Dto(r);
    }

    public async Task<SubscriptionDto> Switch(int id, string caller, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new MaxioException(400, "planHandle is required.");
        var s = await LoadOwned(id, caller, ct);
        var st = State(s);
        if (st is "expired" or "failed_to_create" or "pending") throw Refuse("switch", s);
        var (plan, _) = await ResolveOfferedPlan(planHandle, null, ct);
        if (string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new MaxioException(409, "The subscription is already on that plan.");

        Func<Task<SubscriptionResponse?>> reread = async () =>
            await TryReadSub(id, ct) is { } x && x.Product?.Handle == plan.Handle ? new SubscriptionResponse { Subscription = x } : null;

        if (st is "active" or "trialing")
        {
            await Write(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle } },
            }, cancellationToken: ct), reread);
        }
        else
        {
            // migration is only accepted on active/trialing subscriptions; a product change via update works in any state
            await Write(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
            }, cancellationToken: ct), reread);
        }

        var confirmed = await ReadSub(id, ct);
        if (confirmed.Product?.Handle != plan.Handle)
            throw new MaxioException(502, "The billing system did not apply the plan switch.");
        return ToDto(confirmed);
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageDto> Usage(int id, string caller, DateOnly day, CancellationToken ct)
    {
        await LoadOwned(id, caller, ct);
        var comps = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component)
            .Where(c => c != null && c.ArchivedAt == null && c.Kind != null && c.Kind.Value == "metered_component" && c.ComponentId != null)
            .ToList();

        var result = new UsageDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        // the since/until bounds are midnight bounds in the site's zone: ask for a wider window and filter by the local date
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        foreach (var c in metered)
        {
            var componentId = c!.ComponentId!.Value;
            var comp = new UsageComponentDto { ComponentId = componentId, Name = c.Name, UnitName = c.UnitName };
            var done = false;
            for (var page = 1; page <= MaxPages && !done; page++)
            {
                var pageNo = page;
                var batch = await Call(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = pageNo,
                    PerPage = PerPage,
                }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage).Where(u => u?.CreatedAt != null))
                {
                    if (DateOnly.FromDateTime(u!.CreatedAt!.Value.DateTime) != day) continue;
                    var qty = 0m;
                    if (u.Quantity != null)
                    {
                        if (u.Quantity.TryGetInt(out var qi)) qty = qi;
                        else if (u.Quantity.TryGetString(out var qs) && decimal.TryParse(qs, NumberStyles.Any, CultureInfo.InvariantCulture, out var qd)) qty = qd;
                    }
                    comp.Entries.Add(new UsageEntryDto { Id = u.Id, Quantity = qty, Memo = u.Memo, RecordedAt = u.CreatedAt });
                    comp.TotalQuantity += qty;
                }
                if (batch.Count < PerPage) done = true;
                else if (page == MaxPages) { comp.Truncated = true; result.Truncated = true; }
            }
            result.Components.Add(comp);
        }
        return result;
    }
}
