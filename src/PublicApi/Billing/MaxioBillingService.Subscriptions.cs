using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class MaxioBillingService
{
    // ---------- ownership ----------

    /// <summary>Loads the app's own ownership row; a missing row or another shopper's row is a 404 before any Maxio call.</summary>
    private async Task<SubscriptionOwnership> OwnedAsync(int subscriptionId, string? userName, CancellationToken ct)
    {
        var row = await _db.SubscriptionOwnerships.FirstOrDefaultAsync(o => o.SubscriptionId == subscriptionId, ct);
        if (row == null || (userName != null && !string.Equals(row.UserName, userName, StringComparison.Ordinal)))
            throw new BillingException(404, $"Subscription {subscriptionId} was not found.");
        return row;
    }

    // ---------- subscribe ----------

    public async Task<SubscriptionDto> SubscribeAsync(string userName, SubscribeRequest req, CancellationToken ct)
    {
        var plan = await RequirePlanByHandle(req.PlanHandle, ct);
        var claim = new SubscriptionOwnership
        {
            UserName = userName,
            PlanHandle = plan.Handle,
            ClaimReference = "eshop-" + Guid.NewGuid().ToString("N")
        };
        _db.SubscriptionOwnerships.Add(claim);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, $"You already have a subscription to '{plan.Handle}' or are subscribing right now.");
        }

        try
        {
            var customerId = await EnsureCustomerAsync(userName, ct);
            var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), false, ct)).Site;
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            SubscriptionResponse created;
            try
            {
                created = await Call(t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = claim.ClaimReference,
                        }
                    }
                }, NoRetry, t), true, ct);
            }
            catch (BillingException b) when (b.OutcomeUnknown)
            {
                created = await SettleSubscribeAsync(claim);
            }
            var sub = created.Subscription ?? throw new BillingException(502, "The billing system did not return a subscription.");
            claim.SubscriptionId = sub.Id ?? throw new BillingException(502, "The billing system did not return a subscription id.");
            claim.Unknown = false;
            await _db.SaveChangesAsync(CancellationToken.None);
            return await BuildDtoAsync(sub, ct);
        }
        catch (BillingException b) when (!b.OutcomeUnknown && claim.SubscriptionId == null)
        {
            _db.SubscriptionOwnerships.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<SubscriptionResponse> SettleSubscribeAsync(SubscriptionOwnership claim)
    {
        try
        {
            return await Call(t => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = claim.ClaimReference }, cancellationToken: t), false, CancellationToken.None);
        }
        catch (BillingException b) when (b.Refused)
        {
            // Maxio answered "not found": the subscription was definitely not created; the claim is released by the caller.
            throw new BillingException(504, "The billing system did not complete the subscription; nothing was created, please retry.");
        }
        catch (BillingException)
        {
            claim.Unknown = true;
            await _db.SaveChangesAsync(CancellationToken.None);
            _log.LogError("Unknown outcome subscribing; claim {Ref}", claim.ClaimReference);
            throw new BillingException(504, "The outcome of the subscription is unknown; check your subscriptions before retrying.", true);
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var link = await _db.MaxioCustomerLinks.FindAsync(new object[] { userName }, ct);
        if (link?.CustomerId is { } known) return known;
        if (link == null)
        {
            link = new MaxioCustomerLink { UserName = userName };
            _db.MaxioCustomerLinks.Add(link);
            try { await _db.SaveChangesAsync(ct); }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.Entry(link).State = EntityState.Detached;
                for (var i = 0; i < 20; i++)
                {
                    await Task.Delay(500, ct);
                    var other = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == userName, ct);
                    if (other?.CustomerId is { } id) return id;
                }
                throw new BillingException(409, "Your billing account is being set up; try again shortly.");
            }
        }

        try
        {
            int? id = null;
            try
            {
                id = (await Call(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: t), false, ct)).Customer?.Id;
            }
            catch (BillingException b) when (b.Refused && b.Status == 502) { /* Maxio 404: no customer yet */ }
            if (id == null)
            {
                var user = await _users.FindByNameAsync(userName);
                var email = user?.Email ?? throw new BillingException(422, "Your account has no email address, which billing needs.");
                var first = userName.Split('@')[0];
                try
                {
                    id = (await Call(t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = userName }
                        }
                    }, NoRetry, t), true, ct)).Customer?.Id;
                }
                catch (BillingException b) when (b.OutcomeUnknown)
                {
                    id = (await Call(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: t), false, CancellationToken.None)).Customer?.Id;
                }
            }
            link.CustomerId = id ?? throw new BillingException(502, "The billing system did not return a customer id.");
            await _db.SaveChangesAsync(CancellationToken.None);
            return link.CustomerId.Value;
        }
        catch (BillingException)
        {
            if (link.CustomerId == null)
            {
                _db.MaxioCustomerLinks.Remove(link);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            throw;
        }
    }

    // ---------- read ----------

    public async Task<SubscriptionDto> GetSubscriptionAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        await OwnedAsync(subscriptionId, userName, ct);
        return await BuildDtoAsync(await ReadAsync(subscriptionId, ct), ct);
    }

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct) =>
        (await Call(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), false, ct)).Subscription
        ?? throw new BillingException(502, "The billing system returned no subscription.");

    private async Task<SubscriptionDto> BuildDtoAsync(Subscription sub, CancellationToken ct)
    {
        var paidComplete = true;
        decimal? due = sub.BalanceInCents is { } bal ? bal / 100m : null;
        // unknown balance is not "owes nothing"
        var paid = sub.BalanceInCents == 0;
        if (paid)
        {
            var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), false, ct)).Site;
            if (site.RelationshipInvoicingEnabled == true)
            {
                var (invoices, truncated) = await Call(async t => await Paged<Invoice>(async page =>
                    (await _client.Invoices.ListInvoices(new ListInvoicesRequest
                    {
                        SubscriptionId = sub.Id,
                        Status = InvoiceStatus.Open,
                        Page = page,
                        PerPage = PerPage
                    }, cancellationToken: t)).Invoices, 10), false, ct);
                var owed = invoices.Where(i => i.Status == InvoiceStatus.Open)
                    .Select(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0m)
                    .Where(d => d > 0).ToList();
                if (owed.Count > 0) { paid = false; due = owed.Sum(); }
                else if (truncated) { paid = false; paidComplete = false; }
            }
        }
        return new SubscriptionDto(sub.Id ?? 0, sub.Product?.Handle ?? "", sub.Product?.Name ?? "",
            sub.State?.ToString() ?? "", paid, paidComplete, paid ? 0m : due, sub.CurrentPeriodEndsAt);
    }

    // ---------- state changes ----------

    private async Task<SubscriptionDto> StateChange(string userName, int id, Func<Subscription, bool> allowed, string notAllowed,
        Func<CancellationToken, Task<SubscriptionResponse>> write, Func<Subscription, bool> reached, CancellationToken ct)
    {
        await OwnedAsync(id, userName, ct);
        var current = await ReadAsync(id, ct);
        if (!allowed(current)) throw new BillingException(409, notAllowed + $" (the subscription is {current.State}).");
        Subscription result;
        try { result = (await Call(write, true, ct)).Subscription ?? throw new BillingException(502, "No subscription in the answer."); }
        catch (BillingException b) when (b.OutcomeUnknown)
        {
            // settle: re-read what Maxio holds
            try { result = await ReadAsync(id, CancellationToken.None); }
            catch (BillingException) { throw new BillingException(504, "The outcome is unknown; read the subscription before retrying.", true); }
            if (!reached(result)) throw new BillingException(504, "The billing system did not apply the change; please retry.");
        }
        return await BuildDtoAsync(result, ct);
    }

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) =>
        StateChange(user, id, s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing,
            "Only an active subscription can be paused",
            t => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            s => s.State == SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) =>
        StateChange(user, id, s => s.State == SubscriptionState.OnHold,
            "Only a paused subscription can be resumed",
            t => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            s => s.State != SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) =>
        StateChange(user, id, s => s.State != SubscriptionState.Canceled,
            "The subscription is already cancelled",
            t => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            s => s.State == SubscriptionState.Canceled, ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) =>
        StateChange(user, id, s => s.State == SubscriptionState.Canceled,
            "Only a cancelled subscription can be restarted",
            t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true }
            }, NoRetry, t),
            s => s.State != SubscriptionState.Canceled, ct);

    // ---------- switch ----------

    public async Task<SubscriptionDto> SwitchAsync(string userName, int id, SwitchRequest req, CancellationToken ct)
    {
        var owned = await OwnedAsync(id, userName, ct);
        var plan = await RequirePlanByHandle(req.PlanHandle, ct);
        var current = await ReadAsync(id, ct);
        if (current.Product?.Handle == plan.Handle) throw new BillingException(409, "The subscription is already on that plan.");
        if (await _db.SubscriptionOwnerships.AnyAsync(o => o.UserName == userName && o.PlanHandle == plan.Handle, ct))
            throw new BillingException(409, "You already have a subscription to that plan.");

        Subscription result;
        try
        {
            result = (await Call(t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
            }, NoRetry, t), true, ct)).Subscription ?? throw new BillingException(502, "No subscription in the answer.");
        }
        catch (BillingException b) when (b.OutcomeUnknown)
        {
            try { result = await ReadAsync(id, CancellationToken.None); }
            catch (BillingException) { throw new BillingException(504, "The outcome is unknown; read the subscription before retrying.", true); }
        }
        if (result.Product?.Handle != plan.Handle)
            throw new BillingException(502, "The billing system did not put the subscription on the requested plan.");

        // the (shopper, plan) claim follows the plan
        _db.SubscriptionOwnerships.Remove(owned);
        _db.SubscriptionOwnerships.Add(new SubscriptionOwnership
        {
            UserName = userName,
            PlanHandle = plan.Handle,
            ClaimReference = owned.ClaimReference,
            SubscriptionId = id
        });
        await _db.SaveChangesAsync(CancellationToken.None);
        return await BuildDtoAsync(result, ct);
    }

    // ---------- usage ----------

    public async Task<UsageDto> UsageAsync(string userName, int id, string? dateText, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a valid calendar date in the form YYYY-MM-DD.");
        await OwnedAsync(id, userName, ct);

        var comps = await Call(t => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), false, ct);
        var metered = comps.Select(c => c.Component)
            .Where(c => c is { ComponentId: not null } && c.Kind == ComponentKind.MeteredComponent).ToList();

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var rows = new List<UsageComponentDto>();
        var truncatedIds = new List<int>();
        foreach (var c in metered)
        {
            var cid = c!.ComponentId!.Value;
            var (usages, truncated) = await Call(async t => await Paged(page =>
                _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = cid,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PerPage
                }, cancellationToken: t), 50), false, ct);
            if (truncated) truncatedIds.Add(cid);
            decimal total = 0;
            foreach (var u in usages.Select(x => x.Usage))
            {
                // the row's own offset (the site's time zone) decides which day it belongs to
                if (u?.CreatedAt is not { } at || DateOnly.FromDateTime(at.DateTime) != day) continue;
                total += QuantityOf(u);
            }
            rows.Add(new UsageComponentDto(cid, c.Name, total));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd"), truncatedIds.Count == 0, truncatedIds, rows, rows.Sum(r => r.Quantity));
    }

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0m;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "The billing system returned a usage quantity the app cannot read.");
    }

    // ---------- next billing date ----------

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, NextBillingDateRequest req, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(req.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a valid calendar date in the form YYYY-MM-DD.");
        await OwnedAsync(id, null, ct);
        var current = await ReadAsync(id, ct);
        if (current.State != SubscriptionState.Active && current.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription that is {current.State} is not billed on a date.");
        var ends = current.CurrentPeriodEndsAt ?? throw new BillingException(409, "The subscription has no current billing date.");
        var target = new DateTimeOffset(day.ToDateTime(TimeOnly.FromTimeSpan(ends.TimeOfDay)), ends.Offset);
        if (target <= DateTimeOffset.UtcNow) throw new BillingException(422, "The next billing date must be in the future.");

        try
        {
            await Call(t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
            }, NoRetry, t), true, ct);
        }
        catch (BillingException b) when (b.OutcomeUnknown)
        {
            // settled by the confirming read below
        }
        // the update answer carries no next-billing date: confirm from Maxio
        Subscription confirmed;
        try { confirmed = await ReadAsync(id, CancellationToken.None); }
        catch (BillingException) { throw new BillingException(504, "The outcome is unknown; read the subscription before retrying.", true); }
        if (confirmed.CurrentPeriodEndsAt is not { } now || DateOnly.FromDateTime(now.DateTime) != day)
            throw new BillingException(502, "The billing system did not move the billing date to the requested day.");
        return await BuildDtoAsync(confirmed, ct);
    }
}
