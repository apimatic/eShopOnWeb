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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscriptionDto(int? Id, string? State, PlanDto? Plan, bool Paid, long? BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt);

public record UsageComponentDto(int? ComponentId, string? Name, decimal Quantity);

public record UsageDto(DateOnly Date, decimal Total, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

/// <summary>Shopper-facing subscription operations. The caller is the JWT's user name; ownership is enforced on every call.</summary>
public class SubscriptionService
{
    private const int PerPage = 200;
    private readonly MaxioGateway _gw;
    private readonly PlanCatalog _plans;
    private readonly ClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioGateway gw, PlanCatalog plans, ClaimStore claims,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _gw = gw;
        _plans = plans;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    // ---- subscribe -------------------------------------------------------------------------------------------

    public async Task<SubscriptionDto> SubscribeAsync(string user, string handle, CancellationToken ct)
    {
        var plan = await _plans.RequireOfferedByHandleAsync(handle, ct);                       // I1, before any write
        var planHandle = plan.Handle!;

        await using var claim = await _claims.ClaimAsync($"subscribe:{user.ToLowerInvariant()}:{planHandle.ToLowerInvariant()}",
            "A subscription request for this plan", ct);                                        // claim -> SDK call -> release

        var customerId = await EnsureCustomerAsync(user, ct);
        var site = (await _gw.RunAsync((c, t) => c.Sites.ReadSite(cancellationToken: t), ct)).Site;
        var collection = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var reference = Guid.NewGuid().ToString("N");

        Subscription? created;
        try
        {
            var res = await _gw.RunAsync((c, t) => c.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = collection,
                        Reference = reference,
                    }
                }
            }, cancellationToken: t), ct);
            created = res.Subscription;
        }
        catch (BillingUnknownOutcomeException)
        {
            // The write may have landed: settle it by the reference we sent.
            created = await FindByReferenceAsync(reference, ct)
                ?? throw new BillingUnknownOutcomeException("The subscription may or may not have been created; check your subscriptions before retrying.");
        }

        if (created?.Id is null) throw new BillingException(502, "The billing provider did not return the new subscription.");
        _logger.LogInformation("Created Maxio subscription {SubscriptionId} on plan {Plan}", created.Id, planHandle);
        return await ToDtoAsync(await ReadAsync(created.Id.Value, ct), ct);
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _gw.RunAsync((c, t) => c.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t), ct);
            return r.Subscription;
        }
        catch (BillingException e) when (e.Status == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(user, ct);
        if (existing is not null) return existing.Value;

        var appUser = await _users.FindByNameAsync(user);
        var email = appUser?.Email ?? (user.Contains('@') ? user : null)
            ?? throw BillingException.Unprocessable("Your account has no e-mail address to bill.");
        var first = email.Split('@')[0];

        await using var claim = await _claims.ClaimAsync($"customer:{user.ToLowerInvariant()}", "Creating your billing account", ct);
        try
        {
            var created = await _gw.RunAsync((c, t) => c.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = first, LastName = "eShopOnWeb", Email = email, Reference = user }
                }
            }, cancellationToken: t), ct);
            if (created.Customer.Id is { } id) return id;
        }
        catch (BillingException e) when (e is BillingUnknownOutcomeException || e.Status == 422)
        {
            // Unknown outcome, or Maxio already holds that reference (a racing create): settle by re-reading.
            var settled = await FindCustomerAsync(user, ct);
            if (settled is not null) return settled.Value;
            throw;
        }
        throw new BillingException(502, "The billing provider did not return the customer.");
    }

    private async Task<int?> FindCustomerAsync(string user, CancellationToken ct)
    {
        try
        {
            var r = await _gw.RunAsync((c, t) => c.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t), ct);
            return r.Customer.Id;
        }
        catch (BillingException e) when (e.Status == 404)
        {
            return null;
        }
    }

    // ---- read ------------------------------------------------------------------------------------------------

    public async Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken ct) =>
        await ToDtoAsync(await LoadOwnedAsync(user, id, ct), ct);

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        var r = await _gw.RunAsync((c, t) => c.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);
        return r.Subscription ?? throw BillingException.NotFound("Subscription not found.");
    }

    /// <summary>I5: a missing subscription and someone else's subscription answer the same 404.</summary>
    public async Task<Subscription> LoadOwnedAsync(string user, int id, CancellationToken ct)
    {
        Subscription? sub = null;
        try
        {
            sub = await ReadAsync(id, ct);
        }
        catch (BillingException e) when (e.Status == 404)
        {
        }
        if (sub?.Customer?.Reference is null || !string.Equals(sub.Customer.Reference, user, StringComparison.OrdinalIgnoreCase))
        {
            throw BillingException.NotFound("Subscription not found.");
        }
        return sub;
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
    {
        var brands = Array.Empty<Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand>();
        PlanDto? plan = s.Product is null ? null : PlanCatalog.ToDto(s.Product, brands);
        return new SubscriptionDto(s.Id, s.State?.Value, plan, await IsPaidAsync(s, ct), s.BalanceInCents,
            s.CurrentPeriodEndsAt, s.NextAssessmentAt);
    }

    /// <summary>
    /// paid = the shopper owes nothing: balance_in_cents is known and 0, and no open invoice has an amount due.
    /// Unknown (null balance, or the invoice walk hit its cap without proof) counts as not paid.
    /// </summary>
    private async Task<bool> IsPaidAsync(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is not 0) return false;
        const int maxPages = 10;
        for (var page = 1; page <= maxPages; page++)
        {
            var p = page;
            var res = await _gw.RunAsync((c, t) => c.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = p, PerPage = PerPage
            }, cancellationToken: t), ct);
            foreach (var inv in res.Invoices)
            {
                if (!decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) || due > 0) return false;
            }
            if (res.Invoices.Count < PerPage) return true;
        }
        return false;
    }

    // ---- state changes ---------------------------------------------------------------------------------------

    private static bool Is(SubscriptionState? s, params SubscriptionState[] any) => s is not null && any.Any(a => a == s);
    private static bool IsLive(Subscription s) => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing);

    private async Task<SubscriptionDto> TransitionAsync(string user, int id, Func<Subscription, string?> refuse,
        Func<MaxioAdvancedBilling.MaxioAdvancedBillingClient, CancellationToken, Task> write, Func<Subscription, bool> reached,
        string verb, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(user, id, ct);
        var why = refuse(sub);
        if (why is not null) throw BillingException.Conflict(why);

        try
        {
            await _gw.RunAsync(write, ct);
        }
        catch (BillingUnknownOutcomeException)
        {
            // The write may have landed: settle by reading the state back.
            var after = await ReadAsync(id, ct);
            if (!reached(after))
                throw new BillingUnknownOutcomeException($"The {verb} may or may not have been applied; check the subscription before retrying.");
        }
        _logger.LogInformation("Subscription {SubscriptionId}: {Verb}", id, verb);

        var final = await ReadAsync(id, ct);
        return await ToDtoAsync(final, ct);
    }

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) =>
        TransitionAsync(user, id,
            s => IsLive(s) ? null : "Only an active subscription can be paused.",
            (c, t) => c.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            s => Is(s.State, SubscriptionState.OnHold, SubscriptionState.Paused), "pause", ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) =>
        TransitionAsync(user, id,
            s => Is(s.State, SubscriptionState.OnHold, SubscriptionState.Paused) ? null : "The subscription is not paused.",
            (c, t) => c.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            s => !Is(s.State, SubscriptionState.OnHold, SubscriptionState.Paused), "resume", ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) =>
        TransitionAsync(user, id,
            s => Is(s.State, SubscriptionState.Canceled) ? "The subscription is already canceled." : null,
            (c, t) => c.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            s => Is(s.State, SubscriptionState.Canceled), "cancellation", ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) =>
        TransitionAsync(user, id,
            s => Is(s.State, SubscriptionState.Canceled) ? null : "Only a canceled subscription can be restarted.",
            (c, t) => c.SubscriptionStatus.ReactivateSubscription(Reactivate(id), cancellationToken: t),
            s => !Is(s.State, SubscriptionState.Canceled), "restart", ct);

    private static ReactivateSubscriptionOperationRequest Reactivate(int id) => new()
    {
        SubscriptionId = id,
        Body = new ReactivateSubscriptionRequest { PreserveBalance = true },   // a debt owed at cancellation is not forgiven
    };

    // ---- switch plan -----------------------------------------------------------------------------------------

    public async Task<SubscriptionDto> SwitchAsync(string user, int id, string handle, CancellationToken ct)
    {
        var plan = await _plans.RequireOfferedByHandleAsync(handle, ct);                       // I1, before any write
        var target = plan.Handle!;
        var sub = await LoadOwnedAsync(user, id, ct);
        if (string.Equals(sub.Product?.Handle, target, StringComparison.OrdinalIgnoreCase) && IsLive(sub))
            throw BillingException.Conflict("The subscription is already on that plan.");

        bool OnTargetAndLive(Subscription s) => IsLive(s) && string.Equals(s.Product?.Handle, target, StringComparison.OrdinalIgnoreCase);

        try
        {
            if (Is(sub.State, SubscriptionState.OnHold, SubscriptionState.Paused))
            {
                await _gw.RunAsync((c, t) => c.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);
            }

            if (IsLive(sub) || Is(sub.State, SubscriptionState.OnHold, SubscriptionState.Paused))
            {
                await _gw.RunAsync((c, t) => c.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target } },
                }, cancellationToken: t), ct);
            }
            else if (Is(sub.State, SubscriptionState.Canceled, SubscriptionState.TrialEnded, SubscriptionState.Unpaid))
            {
                // Migration refuses a subscription that is not active: change the product, then reactivate.
                await _gw.RunAsync((c, t) => c.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } },
                }, cancellationToken: t), ct);
                await _gw.RunAsync((c, t) => c.SubscriptionStatus.ReactivateSubscription(Reactivate(id), cancellationToken: t), ct);
            }
            else
            {
                // Any other state: let Maxio decide; its refusal reaches the caller as a 4xx.
                await _gw.RunAsync((c, t) => c.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target } },
                }, cancellationToken: t), ct);
            }
        }
        catch (BillingUnknownOutcomeException)
        {
            var after = await ReadAsync(id, ct);
            if (!OnTargetAndLive(after))
                throw new BillingUnknownOutcomeException("The plan switch may or may not have been applied; check the subscription before retrying.");
        }

        // Never report success on a subscription that is not live on the new plan.
        var final = await ReadAsync(id, ct);
        if (!OnTargetAndLive(final))
            throw BillingException.Conflict($"The subscription is now '{final.State?.Value}' on plan '{final.Product?.Handle}'; it could not be put live on '{target}'.");
        _logger.LogInformation("Subscription {SubscriptionId} switched to {Plan}", id, target);
        return await ToDtoAsync(final, ct);
    }

    // ---- usage for a day -------------------------------------------------------------------------------------

    public async Task<UsageDto> UsageAsync(string user, int id, DateOnly day, CancellationToken ct)
    {
        await LoadOwnedAsync(user, id, ct);

        var comps = await _gw.RunAsync((c, t) => c.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);
        var metered = comps.Select(x => x.Component).Where(x => x?.ComponentId is not null && x.Kind == ComponentKind.MeteredComponent).ToList();

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);                                    // until_date is read as midnight, so the day after
        var truncated = false;
        var rows = new List<UsageComponentDto>();

        foreach (var comp in metered)
        {
            decimal sum = 0;
            var done = false;
            for (var page = 1; page <= 25 && !done; page++)
            {
                var p = page;
                var batch = await _gw.RunAsync((c, t) => c.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PerPage,
                }, cancellationToken: t), ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    // created_at carries the site's UTC offset: keep only usages recorded on the requested calendar day.
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) == day)
                    {
                        sum += Quantity(u);
                    }
                }
                if (batch.Count < PerPage) done = true;
                else if (page == 25) truncated = true;
            }
            rows.Add(new UsageComponentDto(comp!.ComponentId, comp.Name, sum));
        }
        return new UsageDto(day, rows.Sum(r => r.Quantity), rows, truncated);
    }

    private static decimal Quantity(Usage u)
    {
        var q = u.Quantity;
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---- staff: next billing date ----------------------------------------------------------------------------

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly? day, DateTimeOffset? instant, CancellationToken ct)
    {
        var sub = await ReadAsync(id, ct);
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure))
            throw BillingException.Conflict($"A subscription that is '{sub.State?.Value}' does not renew, so it has no next billing date to set.");

        // A date-only value is read in the site's zone: send noon in the offset Maxio uses for this subscription.
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var target = instant ?? new DateTimeOffset(day!.Value.ToDateTime(new TimeOnly(12, 0)), offset);
        if (target <= DateTimeOffset.UtcNow) throw BillingException.Unprocessable("The next billing date must be in the future.");

        try
        {
            await _gw.RunAsync((c, t) => c.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
            }, cancellationToken: t), ct);
        }
        catch (BillingUnknownOutcomeException)
        {
            // settled by the read-back below
        }

        // The update response does not echo the billing date: re-read and confirm.
        var after = await ReadAsync(id, ct);
        var landed = after.CurrentPeriodEndsAt ?? after.NextAssessmentAt;
        if (landed is null || DateOnly.FromDateTime(landed.Value.DateTime) != DateOnly.FromDateTime(target.DateTime))
            throw new BillingException(502, "The billing provider did not apply the new next billing date.");
        _logger.LogInformation("Subscription {SubscriptionId}: next billing date set to {Date}", id, target);
        return await ToDtoAsync(after, ct);
    }
}
