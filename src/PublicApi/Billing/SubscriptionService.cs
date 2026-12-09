using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool Paid,
    long BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CanceledAt, DateTimeOffset? OnHoldAt);

public record UsageEntryDto(int? ComponentId, string? ComponentHandle, string? ComponentName, decimal Quantity,
    string? Memo, DateTimeOffset? CreatedAt);

public record UsageForDayDto(int SubscriptionId, string Date, IReadOnlyList<UsageEntryDto> Usages, bool Truncated);

/// <summary>Subscription features. A shopper is the Maxio customer whose reference is their JWT user name.</summary>
public class SubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 25;

    private readonly MaxioGateway _maxio;
    private readonly MaxioClaims _claims;
    private readonly PlanService _plans;
    private readonly UserManager<ApplicationUser> _users;

    public SubscriptionService(MaxioGateway maxio, MaxioClaims claims, PlanService plans, UserManager<ApplicationUser> users)
    {
        _maxio = maxio;
        _claims = claims;
        _plans = plans;
        _users = users;
    }

    // ---- 2. subscribe -------------------------------------------------------------------------

    public Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken ct)
    {
        return _maxio.Run(async token =>
        {
            var plan = await _plans.RequireOfferedHandle(planHandle, token);
            var customerId = await FindOrCreateCustomer(userName, token);

            var site = (await _maxio.Call<SiteResponse>(t => _maxio.Client.Sites.ReadSite(cancellationToken: t), token)).Site;
            // Without card details the subscription is collected by invoice: relationship-invoicing sites
            // call that "remittance", the others "invoice".
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            await using var claim = await _claims.Take($"subscribe:{userName}:{plan.Handle}");
            var startedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            var created = await _maxio.Call<SubscriptionResponse, CreateSubscriptionError>(
                t => _maxio.Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                        }
                    }
                }, cancellationToken: t),
                e => e.Match(onErrorListResponse1: MaxioGateway.Describe, otherwise: MaxioGateway.Raw),
                token,
                reconcile: async t => (await _maxio.Client.Customers.ListCustomerSubscriptions(
                        new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t))
                    .FirstOrDefault(s => s.Subscription.Product?.Handle == plan.Handle && s.Subscription.CreatedAt >= startedAt));
            return ToDto(created.Subscription);
        }, ct);
    }

    private async Task<int> FindOrCreateCustomer(string userName, CancellationToken ct)
    {
        async Task<int?> Find(CancellationToken t)
        {
            try
            {
                var found = await _maxio.Call<CustomerResponse>(x => _maxio.Client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: x), t);
                return found.Customer.Id;
            }
            catch (BillingException ex) when (ex.StatusCode == 404)
            {
                return null;
            }
        }

        var id = await Find(ct);
        if (id != null)
            return id.Value;

        var claim = await _claims.TryTake($"customer:{userName}");
        if (claim == null)
        {
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(500, ct);
                id = await Find(ct);
                if (id != null)
                    return id.Value;
            }
            throw BillingException.Conflict("Your billing account is being set up. Try again in a moment.");
        }

        await using (claim)
        {
            id = await Find(ct);
            if (id != null)
                return id.Value;

            var user = await _users.FindByNameAsync(userName);
            var email = user?.Email ?? userName;
            var created = await _maxio.Call<CustomerResponse, CreateCustomerError>(
                t => _maxio.Client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = userName,
                            LastName = userName,
                            Email = email,
                            Reference = userName,
                        }
                    }
                }, cancellationToken: t),
                e => e.Match(onCustomerErrorResponse1: MaxioGateway.Describe, otherwise: MaxioGateway.Raw),
                ct,
                reconcile: async t => (await Find(t)) is { } found
                    ? new CustomerResponse { Customer = new Customer { Id = found, Reference = userName } } : null);
            return created.Customer.Id ?? throw new BillingException(502, "Billing system returned no customer.");
        }
    }

    // ---- ownership ----------------------------------------------------------------------------

    /// <summary>Reads the subscription and proves it belongs to the user; not-yours looks like not-found.</summary>
    private async Task<Subscription> LoadOwned(string userName, int subscriptionId, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = (await _maxio.Call<SubscriptionResponse>(t => _maxio.Client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct)).Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw BillingException.NotFound($"Subscription {subscriptionId} was not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, userName, StringComparison.Ordinal))
            throw BillingException.NotFound($"Subscription {subscriptionId} was not found.");
        return sub;
    }

    // ---- 3. read ------------------------------------------------------------------------------

    public Task<SubscriptionDto> Get(string userName, int subscriptionId, CancellationToken ct) =>
        _maxio.Run(async token => ToDto(await LoadOwned(userName, subscriptionId, token)), ct);

    // ---- 4/5. state changes -------------------------------------------------------------------

    public Task<SubscriptionDto> Pause(string userName, int subscriptionId, CancellationToken ct) =>
        _maxio.Run(async token =>
        {
            var sub = await LoadOwned(userName, subscriptionId, token);
            if (sub.State == SubscriptionState.OnHold)
                throw BillingException.Conflict("The subscription is already paused.");
            if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
                throw BillingException.Conflict($"A {sub.State} subscription cannot be paused.");

            await using var claim = await _claims.Take($"pause:{subscriptionId}");
            var res = await _maxio.Call<SubscriptionResponse, PauseSubscriptionError>(
                t => _maxio.Client.SubscriptionStatus.PauseSubscription(
                    new PauseSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t),
                e => e.Match(onErrorListResponse1: MaxioGateway.Describe, otherwise: MaxioGateway.Raw),
                token,
                reconcile: async t => await StateReached(subscriptionId, s => s.State == SubscriptionState.OnHold, t));
            return ToDto(res.Subscription);
        }, ct);

    public Task<SubscriptionDto> Resume(string userName, int subscriptionId, CancellationToken ct) =>
        _maxio.Run(async token =>
        {
            var sub = await LoadOwned(userName, subscriptionId, token);
            if (sub.State != SubscriptionState.OnHold)
                throw BillingException.Conflict("Only a paused subscription can be resumed.");

            await using var claim = await _claims.Take($"resume:{subscriptionId}");
            var res = await _maxio.Call<SubscriptionResponse, ResumeSubscriptionError>(
                t => _maxio.Client.SubscriptionStatus.ResumeSubscription(
                    new ResumeSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t),
                e => e.Match(onErrorListResponse1: MaxioGateway.Describe, otherwise: MaxioGateway.Raw),
                token,
                reconcile: async t => await StateReached(subscriptionId, s => s.State != SubscriptionState.OnHold, t));
            return ToDto(res.Subscription);
        }, ct);

    public Task<SubscriptionDto> Cancel(string userName, int subscriptionId, CancellationToken ct) =>
        _maxio.Run(async token =>
        {
            var sub = await LoadOwned(userName, subscriptionId, token);
            if (sub.State == SubscriptionState.Canceled)
                throw BillingException.Conflict("The subscription is already cancelled.");

            await using var claim = await _claims.Take($"cancel:{subscriptionId}");
            var res = await _maxio.Call<SubscriptionResponse, CancelSubscriptionError>(
                t => _maxio.Client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t),
                e => e.Match(
                    onCancelSubscriptionErrorResponse: r => r.ToString() ?? "Maxio rejected the request",
                    onNoContent: MaxioGateway.Raw,
                    otherwise: MaxioGateway.Raw),
                token,
                reconcile: async t => await StateReached(subscriptionId, s => s.State == SubscriptionState.Canceled, t));
            return ToDto(res.Subscription);
        }, ct);

    public Task<SubscriptionDto> Restart(string userName, int subscriptionId, CancellationToken ct) =>
        _maxio.Run(async token =>
        {
            var sub = await LoadOwned(userName, subscriptionId, token);
            if (sub.State != SubscriptionState.Canceled)
                throw BillingException.Conflict("Only a cancelled subscription can be restarted.");

            await using var claim = await _claims.Take($"restart:{subscriptionId}");
            var res = await Reactivate(subscriptionId, token);
            return ToDto(res.Subscription);
        }, ct);

    private Task<SubscriptionResponse> Reactivate(int subscriptionId, CancellationToken token) =>
        _maxio.Call<SubscriptionResponse, ReactivateSubscriptionError>(
            t => _maxio.Client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) },
                },
                new RequestOptions { MaxRetries = 0 }, // a PUT that charges: never resent by the SDK
                t),
            e => e.Match(onErrorListResponse1: MaxioGateway.Describe, otherwise: MaxioGateway.Raw),
            token,
            reconcile: async t => await StateReached(subscriptionId, s => s.State != SubscriptionState.Canceled, t));

    private Task<SubscriptionResponse> UpdateProduct(int subscriptionId, string handle, CancellationToken token,
        Func<CancellationToken, Task<SubscriptionResponse?>>? landed) =>
        _maxio.Call<SubscriptionResponse, UpdateSubscriptionError>(
            t => _maxio.Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
            }, cancellationToken: t),
            e => e.Match(onErrorListResponse1: MaxioGateway.Describe, otherwise: MaxioGateway.Raw),
            token, reconcile: landed);

    // ---- 6. switch plan -----------------------------------------------------------------------

    public Task<SubscriptionDto> Switch(string userName, int subscriptionId, string? planHandle, CancellationToken ct) =>
        _maxio.Run(async token =>
        {
            var sub = await LoadOwned(userName, subscriptionId, token);
            var plan = await _plans.RequireOfferedHandle(planHandle, token);
            if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                throw BillingException.Conflict("The subscription is already on that plan.");

            await using var claim = await _claims.Take($"switch:{subscriptionId}");
            Task<SubscriptionResponse?> Landed(CancellationToken t) =>
                StateReached(subscriptionId, s => s.Product?.Handle == plan.Handle, t);

            var wasCanceled = sub.State == SubscriptionState.Canceled;
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                await _maxio.Call<SubscriptionResponse, MigrateSubscriptionProductError>(
                    t => _maxio.Client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, cancellationToken: t),
                    e => e.Match(onErrorListResponse1: MaxioGateway.Describe, otherwise: MaxioGateway.Raw),
                    token, reconcile: Landed);
            }
            else
            {
                // Migration only takes active or trialing subscriptions; any other state (cancelled, paused, ...)
                // is moved to the new product through a plain subscription update.
                await UpdateProduct(subscriptionId, plan.Handle, token, Landed);
            }

            if (wasCanceled)
            {
                // Switching puts the shopper on the new plan: a cancelled subscription is brought back too.
                try
                {
                    await Reactivate(subscriptionId, token);
                }
                catch (BillingException)
                {
                    // could not restart on the new plan (e.g. Maxio refused): leave the subscription on its old plan
                    try { await UpdateProduct(subscriptionId, sub.Product!.Handle!, token, null); }
                    catch (BillingException) { /* best effort */ }
                    throw;
                }
            }

            var after = (await _maxio.Call<SubscriptionResponse>(t => _maxio.Client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), token)).Subscription;
            if (after.Product?.Handle != plan.Handle)
                throw new BillingException(502, "Billing system did not move the subscription to the new plan.");
            return ToDto(after);
        }, ct);

    // ---- 7. usage for one day -----------------------------------------------------------------

    public Task<UsageForDayDto> UsageForDay(string userName, int subscriptionId, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required, formatted YYYY-MM-DD.");

        return _maxio.Run(async token =>
        {
            await LoadOwned(userName, subscriptionId, token);

            var components = await _maxio.Call<IReadOnlyList<SubscriptionComponentResponse>>(
                t => _maxio.Client.SubscriptionComponents.ListSubscriptionComponents(
                    new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, cancellationToken: t), token);
            var metered = components.Select(c => c.Component)
                .Where(c => c is { ComponentId: not null } && c.ArchivedAt == null && c.Kind == ComponentKind.MeteredComponent)
                .ToList();

            // Maxio compares the since/until dates at UTC midnight while a record is stamped in the site's own
            // offset, so the window is widened by a day on each side and the exact day is cut below.
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(-1);
            var until = since.AddDays(3);
            var entries = new List<UsageEntryDto>();
            var truncated = false;
            foreach (var comp in metered)
            {
                for (var page = 1; ; page++)
                {
                    var batch = await _maxio.Call<IReadOnlyList<UsageResponse>>(
                        t => _maxio.Client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                        {
                            SubscriptionIdOrReference = subscriptionId,
                            ComponentId = comp!.ComponentId!.Value,
                            SinceDate = since,
                            UntilDate = until,
                            Page = page,
                            PerPage = PerPage,
                        }, cancellationToken: t), token);
                    foreach (var u in batch.Select(b => b.Usage))
                    {
                        // the window is wider than the day: keep only the records stamped on day D (in the site's offset).
                        if (u.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day)
                            continue;
                        if (u.SubscriptionId != null && u.SubscriptionId != subscriptionId)
                            continue;
                        entries.Add(new UsageEntryDto(comp!.ComponentId, u.ComponentHandle ?? comp.ComponentHandle,
                            comp.Name, ReadQuantity(u.Quantity), u.Memo, u.CreatedAt));
                    }
                    if (batch.Count < PerPage)
                        break;
                    if (page >= MaxPages)
                    {
                        truncated = true;
                        break;
                    }
                }
            }
            return new UsageForDayDto(subscriptionId, day.ToString("yyyy-MM-dd"), entries, truncated);
        }, ct);
    }

    private static decimal ReadQuantity(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---- 10. next billing date (staff) --------------------------------------------------------

    public Task<SubscriptionDto> SetNextBillingDate(int subscriptionId, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required, formatted YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw BillingException.BadRequest("date must be in the future.");
        // a bare date means noon in the site's time zone; noon UTC is sent as an explicit instant
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

        return _maxio.Run(async token =>
        {
            Subscription sub;
            try
            {
                sub = (await _maxio.Call<SubscriptionResponse>(t => _maxio.Client.Subscriptions.ReadSubscription(
                    new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), token)).Subscription;
            }
            catch (BillingException ex) when (ex.StatusCode == 404)
            {
                throw BillingException.NotFound($"Subscription {subscriptionId} was not found.");
            }
            if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing
                  || sub.State == SubscriptionState.PastDue || sub.State == SubscriptionState.SoftFailure))
                throw BillingException.Conflict($"A subscription in state '{sub.State}' is not billed, so it has no next billing date to set.");

            await _maxio.Call<SubscriptionResponse, UpdateSubscriptionError>(
                t => _maxio.Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { NextBillingAt = at }
                    }
                }, cancellationToken: t),
                e => e.Match(onErrorListResponse1: MaxioGateway.Describe, otherwise: MaxioGateway.Raw),
                token,
                reconcile: async t => await StateReached(subscriptionId, s => s.CurrentPeriodEndsAt?.UtcDateTime.Date == at.UtcDateTime.Date, t));

            // the update answer does not carry the billing date: read it back
            var after = (await _maxio.Call<SubscriptionResponse>(t => _maxio.Client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), token)).Subscription;
            return ToDto(after);
        }, ct);
    }

    // ---- helpers ------------------------------------------------------------------------------

    private async Task<SubscriptionResponse?> StateReached(int subscriptionId, Func<Subscription, bool> reached, CancellationToken t)
    {
        var res = await _maxio.Client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t);
        return reached(res.Subscription) ? res : null;
    }

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name,
        Paid: (s.BalanceInCents ?? throw new BillingException(502, "Billing system did not report the balance.")) <= 0,
        BalanceInCents: s.BalanceInCents.Value,
        s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt, s.OnHoldAt);
}
