using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Shopper subscription features (and the staff next-billing-date write).</summary>
public sealed class SubscriptionService
{
    private const int InvoicePerPage = 200;
    private const int InvoiceMaxPages = 10;
    private const int UsagePerPage = 200;
    private const int UsageMaxPages = 25;

    private readonly MaxioGateway _maxio;
    private readonly PlanCatalog _plans;
    private readonly Turns _turns;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioGateway maxio, PlanCatalog plans, Turns turns,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _plans = plans;
        _turns = turns;
        _users = users;
        _logger = logger;
    }

    // ---------- identity ----------

    public static string UserName(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token carries no user name.");
        return name;
    }

    public static string ReferenceFor(string userName) => "eshop-user:" + userName.ToLowerInvariant();

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Read("ReadCustomerByReference",
                (c, o, t) => c.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, o, t), ct);
            return r.Customer;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    /// <summary>The Maxio customer standing for the shopper; created on first use.</summary>
    private Task<Customer> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var reference = ReferenceFor(userName);
        return _turns.Take("customer|" + reference, async () =>
        {
            var existing = await FindCustomerAsync(reference, ct);
            if (existing != null) return existing;

            var appUser = await _users.FindByNameAsync(userName);
            var email = appUser?.Email;
            if (string.IsNullOrWhiteSpace(email))
                throw new BillingException(422, "The signed-in user has no e-mail address, so a billing account cannot be created.");
            var local = email.Split('@')[0];
            try
            {
                var created = await _maxio.Write("CreateCustomer", (c, o, t) => c.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = local,
                                LastName = "Shopper",
                                Email = email,
                                Reference = reference
                            }
                        }
                    }, o, t));
                return created.Customer;
            }
            catch (BillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
            {
                // Dropped connection, or "reference already taken": the customer read settles it.
                var again = await FindCustomerAsync(reference, ct);
                if (again != null) return again;
                throw;
            }
        }, ct);
    }

    private static bool IsOwner(Subscription s, string reference) =>
        string.Equals(s.Customer?.Reference, reference, StringComparison.Ordinal);

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        var r = await _maxio.Read("ReadSubscription",
            (c, o, t) => c.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, o, t), ct);
        return r.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    /// <summary>Reads the subscription and 404s unless it belongs to the caller.</summary>
    private async Task<Subscription> GetOwnedAsync(int id, ClaimsPrincipal user, CancellationToken ct)
    {
        var reference = ReferenceFor(UserName(user));
        Subscription sub;
        try { sub = await ReadAsync(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!IsOwner(sub, reference)) throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static string St(Subscription s) => s.State?.Value ?? "";
    private static bool IsLive(Subscription s) => St(s) is not ("canceled" or "expired" or "failed_to_create");

    // ---------- DTO / paid ----------

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
    {
        var due = (s.BalanceInCents ?? 0) > 0 ? (s.BalanceInCents ?? 0) / 100m : 0m;
        var openDue = await OpenInvoicesDueAsync(s.Id ?? 0, ct);
        var owed = Math.Max(due, openDue);
        var paid = owed <= 0 && St(s) is not ("past_due" or "unpaid" or "soft_failure");
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = St(s),
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            Paid = paid,
            BalanceDue = owed,
            NextBillingAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
            CreatedAt = s.CreatedAt
        };
    }

    private async Task<decimal> OpenInvoicesDueAsync(int subscriptionId, CancellationToken ct)
    {
        decimal total = 0;
        for (var page = 1; ; page++)
        {
            if (page > InvoiceMaxPages)
            {
                if (total > 0) return total;
                throw new BillingException(502, "Could not determine whether the subscription is paid; try again.");
            }
            var p = page;
            var r = await _maxio.Read("ListInvoices", (c, o, t) => c.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = subscriptionId,
                Status = InvoiceStatus.Open,
                Page = p,
                PerPage = InvoicePerPage
            }, o, t), ct);
            var invoices = r.Invoices ?? new List<Invoice>();
            if (invoices.Count == 0) return total;
            foreach (var inv in invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d > 0)
                    total += d;
        }
    }

    // ---------- features 2, 3 ----------

    public async Task<(SubscriptionDto Dto, bool Created)> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct)
    {
        var plan = await _plans.GetOfferedAsync(planHandle, ct);
        var userName = UserName(user);
        var reference = ReferenceFor(userName);
        return await _turns.Take("subscribe|" + reference + "|" + plan.Handle, async () =>
        {
            var customer = await EnsureCustomerAsync(userName, ct);
            var customerId = customer.Id ?? throw new BillingException(502, "The billing account has no id.");

            async Task<Subscription?> FindLiveOnPlan()
            {
                var subs = await _maxio.Read("ListCustomerSubscriptions", (c, o, t) =>
                    c.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, o, t), ct);
                return subs.Select(x => x.Subscription)
                    .FirstOrDefault(s => s != null && IsLive(s) && s.Product?.Handle == plan.Handle);
            }

            var existing = await FindLiveOnPlan();
            if (existing != null) return (await ToDtoAsync(existing, ct), false);

            var site = await _maxio.Read("ReadSite", (c, o, t) => c.Sites.ReadSite(o, t), ct);
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            try
            {
                var created = await _maxio.Write("CreateSubscription", (c, o, t) => c.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method
                            }
                        }
                    }, o, t));
                var fresh = created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.", true);
                return (await ToDtoAsync(await ReadAsync(fresh.Id ?? 0, ct), ct), true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var found = await FindLiveOnPlan();
                if (found != null) return (await ToDtoAsync(found, ct), true);
                throw;
            }
        }, ct);
    }

    public async Task<SubscriptionDto> GetAsync(ClaimsPrincipal user, int id, CancellationToken ct)
        => await ToDtoAsync(await GetOwnedAsync(id, user, ct), ct);

    // ---------- features 4-6 ----------

    private async Task<SubscriptionDto> FinishAsync(int id, CancellationToken ct)
        => await ToDtoAsync(await ReadAsync(id, ct), ct);

    /// <summary>Runs one write; a dropped connection is settled by a read that must show the state the write leaves.</summary>
    private async Task<SubscriptionDto> TransitionAsync(int id, Func<Subscription, bool> done, Func<Task> write, CancellationToken ct)
    {
        try { await write(); }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var now = await ReadAsync(id, ct);
            if (done(now)) return await ToDtoAsync(now, ct);
            throw;
        }
        return await FinishAsync(id, ct);
    }

    public Task<SubscriptionDto> PauseAsync(ClaimsPrincipal user, int id, CancellationToken ct) =>
        _turns.Take("sub|" + id, async () =>
        {
            var sub = await GetOwnedAsync(id, user, ct);
            if (St(sub) == "on_hold") return await ToDtoAsync(sub, ct);
            if (!IsLive(sub))
                throw new BillingException(409, $"A {St(sub)} subscription cannot be paused.");
            return await TransitionAsync(id, s => St(s) == "on_hold",
                () => _maxio.Write("PauseSubscription", (c, o, t) =>
                    c.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, o, t)), ct);
        }, ct);

    public Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal user, int id, CancellationToken ct) =>
        _turns.Take("sub|" + id, async () =>
        {
            var sub = await GetOwnedAsync(id, user, ct);
            if (St(sub) != "on_hold")
                throw new BillingException(409, $"Only a paused subscription can be resumed; this one is {St(sub)}.");
            return await TransitionAsync(id, s => St(s) != "on_hold" && IsLive(s),
                () => _maxio.Write("ResumeSubscription", (c, o, t) =>
                    c.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, o, t)), ct);
        }, ct);

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int id, CancellationToken ct) =>
        _turns.Take("sub|" + id, async () =>
        {
            var sub = await GetOwnedAsync(id, user, ct);
            if (St(sub) == "canceled") return await ToDtoAsync(sub, ct);
            if (!IsLive(sub))
                throw new BillingException(409, $"A {St(sub)} subscription cannot be cancelled.");
            return await TransitionAsync(id, s => St(s) == "canceled",
                () => _maxio.Write("CancelSubscription", (c, o, t) =>
                    c.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, o, t)), ct);
        }, ct);

    public Task<SubscriptionDto> RestartAsync(ClaimsPrincipal user, int id, CancellationToken ct) =>
        _turns.Take("sub|" + id, async () =>
        {
            var sub = await GetOwnedAsync(id, user, ct);
            if (St(sub) != "canceled")
                throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is {St(sub)}.");
            return await TransitionAsync(id, s => St(s) != "canceled",
                () => _maxio.Write("ReactivateSubscription", (c, o, t) =>
                    c.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, o, t)), ct);
        }, ct);

    public Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int id, string? planHandle, CancellationToken ct) =>
        _turns.Take("sub|" + id, async () =>
        {
            var plan = await _plans.GetOfferedAsync(planHandle, ct);
            var sub = await GetOwnedAsync(id, user, ct);
            if (sub.Product?.Handle == plan.Handle) return await ToDtoAsync(sub, ct);

            var state = St(sub);
            Func<Task> write = state is "active" or "trialing"
                ? () => _maxio.Write("MigrateSubscriptionProduct", (c, o, t) => c.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, o, t))
                : () => _maxio.Write("UpdateSubscription", (c, o, t) => c.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false }
                        }
                    }, o, t));
            var result = await TransitionAsync(id, s => s.Product?.Handle == plan.Handle, write, ct);
            if (result.PlanHandle != plan.Handle)
                throw new BillingException(422, "The billing system did not move the subscription to that plan.");
            return result;
        }, ct);

    // ---------- feature 7 ----------

    public async Task<UsageDayResponse> UsageAsync(ClaimsPrincipal user, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a real calendar date in the form YYYY-MM-DD.");
        await GetOwnedAsync(id, user, ct);

        var comps = await _maxio.Read("ListSubscriptionComponents", (c, o, t) =>
            c.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, o, t), ct);
        var response = new UsageDayResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);

        foreach (var wrapper in comps)
        {
            var comp = wrapper.Component;
            if (comp?.ComponentId == null || comp.ArchivedAt != null) continue;
            var kind = comp.Kind?.Value;
            if (kind is not ("metered_component" or "prepaid_usage_component")) continue;

            var item = new ComponentUsageDto
            {
                ComponentId = comp.ComponentId,
                ComponentHandle = comp.ComponentHandle,
                Name = comp.Name,
                Kind = kind
            };
            var componentId = comp.ComponentId.Value;
            for (var page = 1; ; page++)
            {
                if (page > UsageMaxPages) { item.Truncated = true; response.Truncated = true; break; }
                var p = page;
                var usages = await _maxio.Read("ListUsages", (c, o, t) => c.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = UsagePerPage
                }, o, t), ct);
                if (usages.Count == 0) break;
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u == null) continue;
                    // Day of a usage = calendar date of created_at in the offset Maxio returned (site time zone).
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    var q = QuantityText(u.Quantity);
                    item.Usages.Add(new UsageEntryDto { Id = u.Id, Quantity = q, Memo = u.Memo, CreatedAt = u.CreatedAt });
                    if (decimal.TryParse(q, NumberStyles.Any, CultureInfo.InvariantCulture, out var n)) item.TotalQuantity += n;
                }
            }
            response.Components.Add(item);
        }
        return response;
    }

    private static string? QuantityText(MaxioAdvancedBilling.Models.AnyOf.QuantityAllocationPreviewItem? q)
    {
        if (q == null) return null;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        if (q.TryGetString(out var s)) return s;
        return null;
    }

    // ---------- feature 10 (staff) ----------

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) =>
        _turns.Take("sub|" + id, async () =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required and must be a real calendar date in the form YYYY-MM-DD.");
            if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
                throw new BillingException(422, "The next billing date must be in the future.");
            var sub = await ReadAsync(id, ct);
            if (St(sub) is not ("active" or "trialing" or "past_due" or "soft_failure"))
                throw new BillingException(409, $"A {St(sub)} subscription is not being billed, so a billing date would never take effect.");
            // Noon UTC falls on the same calendar date in every site time zone from UTC-12 to UTC+11.
            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            bool Matches(Subscription s) => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == day;
            if (Matches(sub)) return await ToDtoAsync(sub, ct);

            var result = await TransitionAsync(id, Matches, () => _maxio.Write("UpdateSubscription", (c, o, t) =>
                c.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, o, t)), ct);
            if (result.NextBillingAt is not { } got || DateOnly.FromDateTime(got.DateTime) != day)
                throw new BillingException(502, $"The billing system moved the next billing date to {result.NextBillingAt:yyyy-MM-dd}, not {day:yyyy-MM-dd}.");
            return result;
        }, ct);
}
