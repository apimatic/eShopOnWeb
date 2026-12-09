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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record SubscriptionDto
{
    public int Id { get; init; }
    public string State { get; init; } = "";
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    /// <summary>true when the shopper owes nothing on the subscription.</summary>
    public bool Paid { get; init; }
    /// <summary>false when the invoice walk hit its page cap before it could be sure.</summary>
    public bool PaidCheckComplete { get; init; } = true;
    public long? BalanceInCents { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
}

public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity, List<UsageEntryDto> Entries);

public record DayUsageDto(string Date, List<ComponentUsageDto> Components, bool Truncated);

/// <summary>Shopper-facing subscription operations. Ownership: Maxio customer reference == JWT user name.</summary>
public class BillingService
{
    private const int MAX_USAGE_PAGES = 50;
    private const int MAX_INVOICE_PAGES = 10;
    private const int PER_PAGE = 200;

    private readonly MaxioGateway _maxio;
    private readonly PlanCatalogue _catalogue;
    private readonly ClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioGateway maxio, PlanCatalogue catalogue, ClaimStore claims,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _catalogue = catalogue;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    private MaxioAdvancedBilling.MaxioAdvancedBillingClient Client => _maxio.Client;

    // ---- plans -------------------------------------------------------------------------------

    public Task<PlansResult> ListPlansAsync(CancellationToken ct) => _catalogue.ReadAsync(ct);

    // ---- subscribe ---------------------------------------------------------------------------

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw BillingException.Invalid("A plan handle is required.");

        // the handle must be one the plans list offers
        var plan = (await _catalogue.ReadCompleteAsync(ct)).FirstOrDefault(p => p.Handle == planHandle.Trim());
        if (plan == null)
            throw BillingException.Invalid($"'{planHandle}' is not a plan that can be subscribed to.");

        var claimKey = $"subscribe:{user}:{plan.Handle}";
        await _claims.ClaimAsync(claimKey, "A subscription request for this plan", ct);
        var settled = true;
        try
        {
            var customerId = await EnsureCustomerAsync(user, ct);

            var existing = await _maxio.Call("ListCustomerSubscriptions", () =>
                Client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
            if (existing.Any(s => s.Subscription?.Product?.Handle == plan.Handle &&
                                  s.Subscription.State != SubscriptionState.Canceled))
                throw BillingException.Conflict("You already have a subscription to this plan.");

            var site = await _maxio.Call("ReadSite", () => Client.Sites.ReadSite(cancellationToken: ct));
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var reference = Guid.NewGuid().ToString("N");

            SubscriptionResponse created;
            try
            {
                created = await _maxio.Call("CreateSubscription", () =>
                    Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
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
                    }, cancellationToken: ct));
            }
            catch (MaxioUnknownOutcomeException)
            {
                // the write may have landed: look it up by the reference we sent
                var found = await FindByReferenceAsync(customerId, reference);
                if (found == null)
                {
                    settled = false; // keep the claim; the stale-claim sweep releases it
                    throw new BillingException(409, "The subscription request could not be confirmed. Check your subscriptions before trying again.");
                }
                created = new SubscriptionResponse { Subscription = found };
            }
            var sub = created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            _logger.LogInformation("Subscribed {User} to {Plan} (subscription {Id})", user, plan.Handle, sub.Id);
            return await ToDtoAsync(sub, ct);
        }
        finally
        {
            if (settled) await _claims.ReleaseAsync(claimKey);
        }
    }

    private async Task<Subscription?> FindByReferenceAsync(int customerId, string reference)
    {
        try
        {
            var list = await _maxio.Call("ListCustomerSubscriptions", () =>
                Client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }));
            return list.Select(s => s.Subscription).FirstOrDefault(s => s?.Reference == reference);
        }
        catch (BillingException)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        var id = await FindCustomerAsync(user, ct);
        if (id != null) return id.Value;

        var claimKey = $"customer:{user}";
        try
        {
            await _claims.ClaimAsync(claimKey, "Creating your billing profile", ct);
        }
        catch (BillingException)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            id = await FindCustomerAsync(user, ct);
            if (id != null) return id.Value;
            throw;
        }
        var settled = true;
        try
        {
            var identity = await _users.FindByNameAsync(user);
            if (identity?.Email == null)
                throw BillingException.Invalid("Your account has no email address, which billing requires.");
            try
            {
                var created = await _maxio.Call("CreateCustomer", () =>
                    Client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = user, LastName = user, Email = identity.Email, Reference = user },
                        },
                    }, cancellationToken: ct));
                return created.Customer.Id ?? throw new BillingException(502, "The billing system returned no customer id.");
            }
            catch (MaxioUnknownOutcomeException)
            {
                id = await FindCustomerAsync(user, ct);
                if (id != null) return id.Value;
                settled = false;
                throw;
            }
        }
        finally
        {
            if (settled) await _claims.ReleaseAsync(claimKey);
        }
    }

    private async Task<int?> FindCustomerAsync(string user, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Call("ReadCustomerByReference", () =>
                Client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct));
            return string.Equals(r.Customer.Reference, user, StringComparison.Ordinal) ? r.Customer.Id : null;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    // ---- read / paid -------------------------------------------------------------------------

    /// <summary>Reads a subscription and answers 404 unless it belongs to the caller.</summary>
    private async Task<Subscription> ReadOwnedAsync(string user, int id, CancellationToken ct)
    {
        var r = await _maxio.Call("ReadSubscription", () =>
            Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        var sub = r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw BillingException.NotFound("Subscription not found.");
        return sub;
    }

    public async Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken ct) =>
        await ToDtoAsync(await ReadOwnedAsync(user, id, ct), ct);

    private async Task<SubscriptionDto> ToDtoAsync(Subscription sub, CancellationToken ct)
    {
        var (paid, complete) = await IsPaidAsync(sub, ct);
        return new SubscriptionDto
        {
            Id = sub.Id ?? 0,
            State = sub.State?.Value ?? "",
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            Paid = paid,
            PaidCheckComplete = complete,
            BalanceInCents = sub.BalanceInCents,
            CurrentPeriodEndsAt = sub.CurrentPeriodEndsAt,
        };
    }

    /// <summary>Paid = nothing outstanding on the subscription balance and no open invoice with an amount due.</summary>
    private async Task<(bool Paid, bool Complete)> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is null or > 0) return (false, true);
        if (sub.Id == null) return (false, true);

        for (var page = 1; page <= MAX_INVOICE_PAGES; page++)
        {
            var r = await _maxio.Call("ListInvoices", () =>
                Client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = PER_PAGE,
                }, cancellationToken: ct));
            foreach (var inv in r.Invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return (false, true);
            }
            if (r.Invoices.Count < PER_PAGE) return (true, true);
        }
        return (false, false); // cap hit without proof: not reported as paid
    }

    // ---- status changes ----------------------------------------------------------------------

    private static string S(Subscription s) => s.State?.Value ?? "";

    private async Task<SubscriptionDto> ChangeStateAsync(string user, int id, string op,
        Func<Subscription, string?> precondition, Func<Task<SubscriptionResponse>> write,
        Func<Subscription, bool> reachedTarget, CancellationToken ct)
    {
        var current = await ReadOwnedAsync(user, id, ct);
        var why = precondition(current);
        if (why != null) throw BillingException.Conflict(why);

        Subscription updated;
        try
        {
            var r = await _maxio.Call(op, write);
            updated = r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        }
        catch (MaxioUnknownOutcomeException)
        {
            updated = await ReadOwnedAsync(user, id, ct); // settle: what does Maxio hold now?
            if (!reachedTarget(updated))
                throw new BillingException(409, "The change could not be confirmed. Check the subscription before trying again.");
        }
        catch (BillingException ex) when (ex.StatusCode == 422)
        {
            throw BillingException.Conflict(ex.Message);
        }
        _logger.LogInformation("{Op} subscription {Id} for {User}: now {State}", op, id, user, S(updated));
        return await ToDtoAsync(updated, ct);
    }

    private static readonly string[] Pausable = { "active", "trialing", "past_due", "soft_failure" };

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) =>
        ChangeStateAsync(user, id, "PauseSubscription",
            s => Pausable.Contains(S(s)) ? null : $"A subscription that is {Describe(s)} cannot be paused.",
            () => Client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            s => S(s) == "on_hold", ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) =>
        ChangeStateAsync(user, id, "ResumeSubscription",
            s => S(s) == "on_hold" ? null : $"Only a paused subscription can be resumed; this one is {Describe(s)}.",
            () => Client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            s => S(s) != "on_hold", ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) =>
        ChangeStateAsync(user, id, "CancelSubscription",
            s => S(s) == "canceled" ? "This subscription is already cancelled." : null,
            () => Client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            s => S(s) == "canceled", ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) =>
        ChangeStateAsync(user, id, "ReactivateSubscription",
            s => S(s) is "canceled" or "unpaid" or "trial_ended" ? null : $"Only a cancelled subscription can be restarted; this one is {Describe(s)}.",
            () => Client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true },
            }, cancellationToken: ct),
            s => S(s) != "canceled", ct);

    private static string Describe(Subscription s) => S(s).Replace('_', ' ');

    // ---- switch ------------------------------------------------------------------------------

    public async Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw BillingException.Invalid("A plan handle is required.");
        var handle = planHandle.Trim();

        var current = await ReadOwnedAsync(user, id, ct);
        var plan = (await _catalogue.ReadCompleteAsync(ct)).FirstOrDefault(p => p.Handle == handle);
        if (plan == null)
            throw BillingException.Invalid($"'{planHandle}' is not a plan that can be subscribed to.");
        if (current.Product?.Handle == handle)
            throw BillingException.Conflict("The subscription is already on this plan.");

        Subscription updated;
        try
        {
            var r = await _maxio.Call("UpdateSubscription", () =>
                Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } },
                }, cancellationToken: ct));
            updated = r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        }
        catch (MaxioUnknownOutcomeException)
        {
            updated = await ReadOwnedAsync(user, id, ct);
            if (updated.Product?.Handle != handle)
                throw new BillingException(409, "The plan change could not be confirmed. Check the subscription before trying again.");
        }
        catch (BillingException ex) when (ex.StatusCode == 422)
        {
            throw BillingException.Conflict(ex.Message);
        }

        if (updated.Product?.Handle != handle)
        {
            updated = await ReadOwnedAsync(user, id, ct); // the answer may predate the change: re-read
            if (updated.Product?.Handle != handle)
                throw new BillingException(502, "The billing system did not move the subscription to the new plan.");
        }
        _logger.LogInformation("Switched subscription {Id} for {User} to {Plan}", id, user, handle);

        // a cancelled subscription is not on any plan until it is restarted: switching puts the shopper on the new plan
        if (S(updated) == "canceled")
            return await RestartAsync(user, id, ct);
        return await ToDtoAsync(updated, ct);
    }

    // ---- usage for a day ---------------------------------------------------------------------

    public async Task<DayUsageDto> UsageAsync(string user, int id, DateOnly day, CancellationToken ct)
    {
        await ReadOwnedAsync(user, id, ct);

        var components = await _maxio.Call("ListSubscriptionComponents", () =>
            Client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        // Maxio's since/until filter does not follow the site calendar that created_at is shown in (observed in the
        // sandbox: a 03:28+05:00 entry is found by since=previous day, not by since=its own day), and until is
        // inclusive. So ask for the day either side and keep only entries whose own date is the chosen day.
        var since = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero).AddDays(-1);
        var until = since.AddDays(2);
        var result = new List<ComponentUsageDto>();
        var truncated = false;

        foreach (var cw in components)
        {
            var c = cw.Component;
            if (c?.ComponentId == null || c.Kind != ComponentKind.MeteredComponent) continue;
            var componentId = c.ComponentId.Value;
            var entries = new List<UsageEntryDto>();

            for (var page = 1; ; page++)
            {
                if (page > MAX_USAGE_PAGES) { truncated = true; break; }
                var usages = await _maxio.Call("ListUsages", () =>
                    Client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PER_PAGE,
                    }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // created_at arrives in the site's time zone: its own calendar date is the site-local day
                    if (u.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.Id, Quantity(u.Quantity), u.Memo, u.CreatedAt));
                }
                if (usages.Count < PER_PAGE) break;
            }
            result.Add(new ComponentUsageDto(componentId, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries));
        }
        return new DayUsageDto(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal Quantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }
}
