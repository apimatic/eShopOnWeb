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
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing.Services;

public record SubscriptionDto(
    int Id,
    string State,
    bool Paid,
    long BalanceInCents,
    string? PlanHandle,
    string? PlanName,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? UnitName, decimal Quantity);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, decimal TotalQuantity, bool Truncated);

public class SubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 25;

    private readonly MaxioGateway _maxio;
    private readonly ClaimStore _claims;
    private readonly PlanCatalog _plans;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioGateway maxio, ClaimStore claims, PlanCatalog plans, UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _claims = claims;
        _plans = plans;
        _users = users;
        _logger = logger;
    }

    /// <summary>The Maxio customer reference of the caller: the lower-cased JWT name claim.</summary>
    public static string CallerReference(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The caller is not identified.");
        return name.Trim().ToLowerInvariant();
    }

    public static bool IsState(Subscription s, SubscriptionState state) => s.State == state;

    public static SubscriptionDto ToDto(Subscription s)
    {
        if (s.Id == null || s.BalanceInCents == null)
            throw new BillingException(502, "The billing system did not report the subscription balance.");
        return new SubscriptionDto(s.Id.Value, s.State?.ToString() ?? "unknown", s.BalanceInCents.Value <= 0, s.BalanceInCents.Value,
            s.Product?.Handle, s.Product?.Name, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    // ---- reads ----

    public async Task<Subscription> ReadAsync(int subscriptionId)
    {
        var r = await _maxio.Run(ct => _maxio.Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    /// <summary>Reads the subscription and requires it to belong to the caller. Foreign and unknown ids both answer 404.</summary>
    public async Task<Subscription> GetOwnedAsync(ClaimsPrincipal user, int subscriptionId)
    {
        var reference = CallerReference(user);
        Subscription sub;
        try { sub = await ReadAsync(subscriptionId); }
        catch (BillingException e) when (e.StatusCode == 404) { throw NotFound(); }
        if (!string.Equals(sub.Customer?.Reference, reference, StringComparison.OrdinalIgnoreCase)) throw NotFound();
        return sub;
    }

    private static BillingException NotFound() => new(404, "Subscription not found.");

    public async Task<SubscriptionDto> GetAsync(ClaimsPrincipal user, int subscriptionId, CancellationToken requestAborted)
    {
        _maxio.Begin(requestAborted);
        return ToDto(await GetOwnedAsync(user, subscriptionId));
    }

    // ---- subscribe ----

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken requestAborted)
    {
        _maxio.Begin(requestAborted);
        var reference = CallerReference(user);
        var plan = await _plans.RequirePlanByHandleAsync(planHandle);

        await using var claim = await _claims.ClaimAsync($"subscribe:{reference}:{plan.Handle}", requestAborted);

        var site = await _maxio.Run(ct => _maxio.Client.Sites.ReadSite(cancellationToken: ct));
        var collection = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var customerId = await EnsureCustomerAsync(user, reference, requestAborted);
        var subRef = Guid.NewGuid().ToString("N");

        var response = await _maxio.Write(
            ct => _maxio.Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = collection,
                        Reference = subRef,
                    }
                }
            }, cancellationToken: ct),
            async ct =>
            {
                try { return await _maxio.Client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = subRef }, cancellationToken: ct); }
                catch (ApiException e) when ((int)e.StatusCode == 404) { return null; }
            });

        var created = response.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        // Re-read for the balance: the create answer can predate the signup charge.
        return ToDto(await ReadAsync(created.Id!.Value));
    }

    private async Task<int> EnsureCustomerAsync(ClaimsPrincipal user, string reference, CancellationToken requestAborted)
    {
        async Task<int?> Find()
        {
            try
            {
                var c = await _maxio.Run(ct => _maxio.Client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
                return c.Customer.Id;
            }
            catch (BillingException e) when (e.StatusCode == 404) { return null; }
        }

        var existing = await Find();
        if (existing != null) return existing.Value;

        var identityUser = await _users.FindByNameAsync(user.Identity!.Name!);
        var email = identityUser?.Email;
        if (string.IsNullOrWhiteSpace(email)) throw new BillingException(422, "The signed-in account has no e-mail address to bill.");
        var local = email.Split('@')[0];

        await using var claim = await _claims.ClaimAsync($"customer:{reference}", requestAborted);
        existing = await Find();
        if (existing != null) return existing.Value;

        var created = await _maxio.Write(
            ct => _maxio.Client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = reference }
                }
            }, cancellationToken: ct),
            async ct => await _maxio.Client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)
                is { } r ? new CustomerResponse { Customer = r.Customer } : null);
        return created.Customer.Id ?? throw new BillingException(502, "The billing system returned no customer id.");
    }

    // ---- state changes ----

    private async Task<SubscriptionDto> ChangeAsync(
        ClaimsPrincipal user, int id, CancellationToken requestAborted,
        Func<Subscription, Task<string?>> precondition,
        Func<Subscription, CancellationToken, Task<SubscriptionResponse>> call,
        Func<Subscription, bool> done)
    {
        _maxio.Begin(requestAborted);
        await using var claim = await _claims.ClaimAsync($"sub:{id}", requestAborted);
        var sub = await GetOwnedAsync(user, id);
        var problem = await precondition(sub);
        if (problem != null) throw new BillingException(409, problem);

        var result = await _maxio.Write(
            ct => call(sub, ct),
            async ct =>
            {
                var r = await _maxio.Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                return r.Subscription != null && done(r.Subscription) ? r : null;
            });
        var after = await ReadAsync(id);
        if (!done(after)) _logger.LogWarning("Subscription {Id} is in state {State} after a change that should have settled it", id, after.State);
        return ToDto(after);
    }

    public Task<SubscriptionDto> PauseAsync(ClaimsPrincipal user, int id, CancellationToken ct) => ChangeAsync(user, id, ct,
        s => Task.FromResult<string?>(s.State == SubscriptionState.OnHold ? "The subscription is already paused." : null),
        (s, c) => _maxio.Client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        s => s.State == SubscriptionState.OnHold);

    public Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal user, int id, CancellationToken ct) => ChangeAsync(user, id, ct,
        s => Task.FromResult<string?>(s.State == SubscriptionState.OnHold ? null : "Only a paused subscription can be resumed."),
        (s, c) => _maxio.Client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        s => s.State != SubscriptionState.OnHold);

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int id, CancellationToken ct) => ChangeAsync(user, id, ct,
        s => Task.FromResult<string?>(s.State == SubscriptionState.Canceled ? "The subscription is already cancelled." : null),
        (s, c) => _maxio.Client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> RestartAsync(ClaimsPrincipal user, int id, CancellationToken ct) => ChangeAsync(user, id, ct,
        s => Task.FromResult<string?>(s.State == SubscriptionState.Canceled ? null
            : s.State == SubscriptionState.OnHold ? "The subscription is paused; resume it instead."
            : "Only a cancelled subscription can be restarted."),
        (s, c) => _maxio.Client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true }
        }, cancellationToken: c),
        s => s.State != SubscriptionState.Canceled);

    // ---- switch ----

    public async Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int id, string? planHandle, CancellationToken requestAborted)
    {
        _maxio.Begin(requestAborted);
        var plan = await _plans.RequirePlanByHandleAsync(planHandle);
        await using var claim = await _claims.ClaimAsync($"sub:{id}", requestAborted);
        var sub = await GetOwnedAsync(user, id);

        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on that plan.");

        var migratable = sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing;
        if (sub.State == SubscriptionState.Pending || sub.State == SubscriptionState.AwaitingSignup || sub.State == SubscriptionState.FailedToCreate)
            throw new BillingException(409, "The subscription is not ready to change plan yet.");

        Func<CancellationToken, Task<SubscriptionResponse>> migrate = ct => _maxio.Client.SubscriptionProducts.MigrateSubscriptionProduct(
            new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle } }
            }, cancellationToken: ct);

        Func<CancellationToken, Task<SubscriptionResponse>> update = ct => _maxio.Client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
            }, cancellationToken: ct);

        async Task<SubscriptionResponse?> Settle(CancellationToken ct)
        {
            var r = await _maxio.Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return string.Equals(r.Subscription?.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) ? r : null;
        }

        if (migratable)
        {
            await _maxio.Write(migrate, Settle);
        }
        else
        {
            // Maxio refuses a migration for any state but active/trialing, so a product change on a
            // cancelled (or otherwise non-active) subscription goes through the subscription update.
            try
            {
                await _maxio.Write(update, Settle);
            }
            catch (BillingException e) when (e.StatusCode == 422 && sub.State == SubscriptionState.Canceled)
            {
                // Fallback: restart (keeping what is owed), migrate, then put it back to cancelled.
                _logger.LogWarning("Product change on cancelled subscription {Id} refused; falling back to reactivate + migrate", id);
                await _maxio.Write(ct => _maxio.Client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true }
                }, cancellationToken: ct), async ct =>
                {
                    var r = await _maxio.Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                    return r.Subscription?.State != SubscriptionState.Canceled ? r : null;
                });
                await _maxio.Write(migrate, Settle);
            }
        }

        var after = await ReadAsync(id);
        if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(502, "The billing system did not move the subscription to the new plan.");
        return ToDto(after);
    }

    // ---- usage ----

    public async Task<UsageDto> UsageAsync(ClaimsPrincipal user, int id, string? date, CancellationToken requestAborted)
    {
        _maxio.Begin(requestAborted);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        await GetOwnedAsync(user, id);

        var comps = await _maxio.Run(ct => _maxio.Client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component)
            .Where(c => c != null && c.ComponentId != null && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt == null)
            .Select(c => c!).ToList();

        var result = new List<UsageComponentDto>();
        var truncated = false;
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);

        foreach (var c in metered)
        {
            decimal total = 0;
            for (var page = 1; ; page++)
            {
                var usages = await _maxio.Run(ct => _maxio.Client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // The bounds are midnights in the site's zone and the end is inclusive: keep only the picked local day.
                    if (u.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    total += ParseQuantity(u.Quantity);
                }
                if (usages.Count < PerPage) break;
                if (page >= MaxPages) { truncated = true; break; }
            }
            result.Add(new UsageComponentDto(c.ComponentId!.Value, c.ComponentHandle, c.Name, c.UnitName, total));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, result.Sum(r => r.Quantity), truncated);
    }

    private static decimal ParseQuantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "The billing system returned a usage quantity that could not be read.");
    }

    // ---- next billing date (staff) ----

    public async Task<object> SetNextBillingDateAsync(int id, string? date, CancellationToken requestAborted)
    {
        _maxio.Begin(requestAborted);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");

        await using var claim = await _claims.ClaimAsync($"sub:{id}", requestAborted);
        Subscription sub;
        try { sub = await ReadAsync(id); }
        catch (BillingException e) when (e.StatusCode == 404) { throw NotFound(); }

        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, "Only an active or trialing subscription is billed on a set date.");
        if (sub.SnapDay != null)
            throw new BillingException(409, "This subscription is billed on a fixed calendar day (snap day); its next billing date cannot be set freely.");
        if (sub.CurrentPeriodEndsAt == null)
            throw new BillingException(502, "The billing system did not report the subscription's current period.");

        var offset = sub.CurrentPeriodEndsAt.Value.Offset;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new BillingException(422, "The next billing date must be in the future.");

        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        await _maxio.Write(
            ct => _maxio.Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: ct),
            async ct =>
            {
                var r = await _maxio.Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                return r.Subscription?.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == day ? r : null;
            });

        var after = await ReadAsync(id);
        if (after.CurrentPeriodEndsAt is not { } ends || DateOnly.FromDateTime(ends.DateTime) != day)
            throw new BillingException(502, "The billing system did not apply the requested billing date.");
        return new { subscriptionId = id, nextBillingDate = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), currentPeriodEndsAt = after.CurrentPeriodEndsAt, nextAssessmentAt = after.NextAssessmentAt };
    }
}
