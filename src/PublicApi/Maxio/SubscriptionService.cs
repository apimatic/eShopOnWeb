using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool Paid, decimal AmountDue,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CreatedAt);

public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? UnitName, decimal Quantity, int UsageCount);

public record UsageDto(string Date, decimal Quantity, IReadOnlyList<UsageComponentDto> Components);

public class SubscriptionService
{
    private const int PerPage = 200;
    private const int MaxInvoicePages = 25;
    private const int MaxUsagePages = 50;

    private readonly MaxioGateway _gw;
    private readonly PlanService _plans;

    public SubscriptionService(MaxioGateway gateway, PlanService plans)
    {
        _gw = gateway;
        _plans = plans;
    }

    /// <summary>The caller's Maxio customer reference: the JWT name claim, trimmed and lower-cased.</summary>
    public static string CallerReference(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioBillingException(401, "The token carries no user name.");
        return name.Trim().ToLowerInvariant();
    }

    // ---- F2 subscribe ----------------------------------------------------------------------

    public Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct) =>
        _gw.Bounded(MaxioGateway.ShortBudget, ct, async token =>
        {
            var reference = CallerReference(user);
            var plan = await _plans.RequireOfferedHandleAsync(planHandle, token);
            await EnsureCustomerAsync(reference, token);

            var site = await _gw.Read((o, t) => _gw.Client.Sites.ReadSite(requestOptions: o, cancellationToken: t), token);
            var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var subReference = "eshop-sub-" + Guid.NewGuid().ToString("N");

            var response = await _gw.Claimed($"subscribe:{reference}:{plan.Handle.ToLowerInvariant()}", token, () =>
                _gw.WriteSettled<SubscriptionResponse, CreateSubscriptionError>(
                    (o, t) => _gw.Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerReference = reference,
                                PaymentCollectionMethod = method,
                                Reference = subReference,
                            },
                        },
                    }, requestOptions: o, cancellationToken: t),
                    e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Reasons(l.Errors) : null,
                    async t =>
                    {
                        try
                        {
                            var found = await _gw.Read((o, tk) => _gw.Client.Subscriptions.FindSubscription(
                                new FindSubscriptionRequest { Reference = subReference }, requestOptions: o, cancellationToken: tk), t);
                            return found.Subscription is null ? null : found;
                        }
                        catch (MaxioBillingException ex) when (ex.StatusCode == 404) { return null; }
                    },
                    token));

            var sub = response.Subscription ?? throw new MaxioBillingException(502, "The billing service did not return the subscription.");
            return await DescribeAsync(sub, token);
        });

    private async Task EnsureCustomerAsync(string reference, CancellationToken ct)
    {
        async Task<bool> Exists(CancellationToken t)
        {
            try
            {
                await _gw.Read((o, tk) => _gw.Client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, requestOptions: o, cancellationToken: tk), t);
                return true;
            }
            catch (MaxioBillingException ex) when (ex.StatusCode == 404) { return false; }
        }

        if (await Exists(ct)) return;
        await _gw.Claimed($"customer:{reference}", ct, async () =>
        {
            if (await Exists(ct)) return true;
            var email = reference.Contains('@') ? reference : $"{reference}@eshoponweb.invalid";
            var first = reference.Contains('@') ? reference[..reference.IndexOf('@')] : reference;
            await _gw.WriteSettled<CustomerResponse, CreateCustomerError>(
                (o, t) => _gw.Client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference },
                    },
                }, requestOptions: o, cancellationToken: t),
                e => e.TryGetCustomerErrorResponse1(out _) ? "The billing service refused the customer details." : null,
                async t => await Exists(t)
                    ? await _gw.Read((o, tk) => _gw.Client.Customers.ReadCustomerByReference(
                        new ReadCustomerByReferenceRequest { Reference = reference }, requestOptions: o, cancellationToken: tk), t)
                    : null,
                ct);
            return true;
        });
    }

    // ---- F3 read ---------------------------------------------------------------------------

    public Task<SubscriptionDto> GetAsync(ClaimsPrincipal user, int subscriptionId, CancellationToken ct) =>
        _gw.Bounded(MaxioGateway.ShortBudget, ct, async token =>
        {
            var sub = await LoadOwnedAsync(CallerReference(user), subscriptionId, token);
            return await DescribeAsync(sub, token);
        });

    /// <summary>Reads the subscription and requires it to belong to the caller; anything else is a 404.</summary>
    private async Task<Subscription> LoadOwnedAsync(string? callerReference, int subscriptionId, CancellationToken ct)
    {
        var sub = await LoadAsync(subscriptionId, ct);
        if (callerReference is not null)
        {
            var owner = sub.Customer?.Reference?.Trim().ToLowerInvariant();
            if (owner is null || !string.Equals(owner, callerReference, StringComparison.Ordinal))
                throw new MaxioBillingException(404, "No such subscription.");
        }
        return sub;
    }

    private async Task<Subscription> LoadAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await _gw.Read((o, t) => _gw.Client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, requestOptions: o, cancellationToken: t), ct);
        return response.Subscription ?? throw new MaxioBillingException(404, "No such subscription.");
    }

    private async Task<SubscriptionDto> DescribeAsync(Subscription sub, CancellationToken ct)
    {
        var (paid, due) = await EvaluatePaidAsync(sub, ct);
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.ToString(), sub.Product?.Handle, sub.Product?.Name, paid, due,
            sub.CurrentPeriodEndsAt, sub.CreatedAt);
    }

    /// <summary>
    /// paid is false when anything is still owed: a positive balance, an open/processing invoice with an
    /// amount due, or a past_due / unpaid / soft_failure subscription.
    /// </summary>
    private async Task<(bool Paid, decimal AmountDue)> EvaluatePaidAsync(Subscription sub, CancellationToken ct)
    {
        decimal due = 0;
        if ((sub.BalanceInCents ?? 0) > 0) due += (sub.BalanceInCents ?? 0) / 100m;

        for (var page = 1; ; page++)
        {
            if (page > MaxInvoicePages)
                throw new MaxioBillingException(502, "The invoice history is too large to evaluate.");
            var p = page;
            var batch = await _gw.Read((o, t) => _gw.Client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Page = p,
                PerPage = PerPage,
            }, requestOptions: o, cancellationToken: t), ct);
            foreach (var invoice in batch.Invoices)
            {
                if (invoice.Status != InvoiceStatus.Open && invoice.Status != InvoiceStatus.Processing) continue;
                if (decimal.TryParse(invoice.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) && amount > 0)
                    due += amount;
            }
            if (batch.Invoices.Count < PerPage) break;
        }

        var state = sub.State;
        var badState = state == SubscriptionState.PastDue || state == SubscriptionState.Unpaid || state == SubscriptionState.SoftFailure;
        return (!badState && due <= 0, due);
    }

    // ---- F4/F5 state changes -------------------------------------------------------------

    public Task<SubscriptionDto> PauseAsync(ClaimsPrincipal user, int id, CancellationToken ct) =>
        StateChange<PauseSubscriptionError>(user, id, ct, "pause",
            (o, t) => _gw.Client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, requestOptions: o, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Reasons(l.Errors) : null,
            s => s.State == SubscriptionState.OnHold);

    public Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal user, int id, CancellationToken ct) =>
        StateChange<ResumeSubscriptionError>(user, id, ct, "resume",
            (o, t) => _gw.Client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, requestOptions: o, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Reasons(l.Errors) : null,
            s => s.State != SubscriptionState.OnHold);

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int id, CancellationToken ct) =>
        StateChange<CancelSubscriptionError>(user, id, ct, "cancel",
            (o, t) => _gw.Client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, requestOptions: o, cancellationToken: t),
            e => e.TryGetCancelSubscriptionErrorResponse(out var r)
                ? r.Match(
                    onErrorListResponse1: l => MaxioGateway.Reasons(l.Errors),
                    onSingleErrorResponse1: s => s.Error,
                    otherwise: _ => null)
                : null,
            s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> RestartAsync(ClaimsPrincipal user, int id, CancellationToken ct) =>
        StateChange<ReactivateSubscriptionError>(user, id, ct, "restart",
            (o, t) => Reactivate(id, o, t),
            e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Reasons(l.Errors) : null,
            s => s.State != SubscriptionState.Canceled);

    private Task<SubscriptionResponse> Reactivate(int id, MaxioAdvancedBilling.Core.RequestOptions o, CancellationToken t) =>
        _gw.Client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            // keep the balance owed at cancellation: restarting must not forgive debt
            Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true), PreserveBalance = true },
        }, requestOptions: o, cancellationToken: t);

    private Task<SubscriptionDto> StateChange<TError>(ClaimsPrincipal user, int id, CancellationToken ct, string what,
        Func<MaxioAdvancedBilling.Core.RequestOptions, CancellationToken, Task<SubscriptionResponse>> call,
        Func<TError, string?> reason, Func<Subscription, bool> effectApplied)
        where TError : MaxioAdvancedBilling.Core.ErrorResponse.ApiError =>
        _gw.Bounded(MaxioGateway.ShortBudget, ct, async token =>
        {
            await LoadOwnedAsync(CallerReference(user), id, token);
            var result = await _gw.Claimed($"sub:{id}", token, () => _gw.WriteSettled(call, reason, SettleWith(id, effectApplied), token));
            var sub = result.Subscription ?? await LoadAsync(id, token);
            return await DescribeAsync(sub, token);
        });

    private Func<CancellationToken, Task<SubscriptionResponse?>> SettleWith(int id, Func<Subscription, bool> effectApplied) =>
        async t =>
        {
            var r = await _gw.Read((o, tk) => _gw.Client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, requestOptions: o, cancellationToken: tk), t);
            return r.Subscription is not null && effectApplied(r.Subscription) ? r : null;
        };

    // ---- F6 switch plan --------------------------------------------------------------------

    public Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int id, string? planHandle, CancellationToken ct) =>
        _gw.Bounded(MaxioGateway.LongBudget, ct, async token =>
        {
            var current = await LoadOwnedAsync(CallerReference(user), id, token);
            var plan = await _plans.RequireOfferedHandleAsync(planHandle, token);
            if (string.Equals(current.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                throw new MaxioBillingException(409, "The subscription is already on that plan.");

            Func<Subscription, bool> onTarget = s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);

            await _gw.Claimed($"sub:{id}", token, async () =>
            {
                var state = current.State;
                if (state == SubscriptionState.Active || state == SubscriptionState.Trialing)
                {
                    await _gw.WriteSettled<SubscriptionResponse, MigrateSubscriptionProductError>(
                        (o, t) => _gw.Client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration
                                {
                                    ProductHandle = plan.Handle,
                                    PreservePeriod = false,
                                    IncludeTrial = false,
                                    IncludeInitialCharge = false,
                                    IncludeCoupons = true,
                                },
                            },
                        }, requestOptions: o, cancellationToken: t),
                        e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Reasons(l.Errors) : null,
                        SettleWith(id, onTarget), token);
                    return true;
                }

                // Not migratable (e.g. canceled): change the product first, then bring a canceled
                // subscription back so the shopper ends live on the NEW plan.
                await _gw.WriteSettled<SubscriptionResponse, UpdateSubscriptionError>(
                    (o, t) => _gw.Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                    }, requestOptions: o, cancellationToken: t),
                    e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Reasons(l.Errors) : null,
                    SettleWith(id, onTarget), token);

                if (state == SubscriptionState.Canceled || state == SubscriptionState.TrialEnded || state == SubscriptionState.Unpaid)
                {
                    await _gw.WriteSettled<SubscriptionResponse, ReactivateSubscriptionError>(
                        (o, t) => Reactivate(id, o, t),
                        e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Reasons(l.Errors) : null,
                        SettleWith(id, s => s.State != SubscriptionState.Canceled), token);
                }
                return true;
            });

            var after = await LoadAsync(id, token);
            if (!onTarget(after))
                throw new MaxioBillingException(502, "The billing service did not confirm the plan change; check the subscription before retrying.", true);
            return await DescribeAsync(after, token);
        });

    // ---- F7 usage for a day ----------------------------------------------------------------

    public Task<UsageDto> UsageAsync(ClaimsPrincipal user, int id, string? date, CancellationToken ct) =>
        _gw.Bounded(MaxioGateway.LongBudget, ct, async token =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new MaxioBillingException(400, "date must be a real calendar date written yyyy-MM-dd.");

            var sub = await LoadOwnedAsync(CallerReference(user), id, token);

            var components = await _gw.Read((o, t) => _gw.Client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, requestOptions: o, cancellationToken: t), token);
            var metered = components.Select(c => c.Component)
                .Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent)
                .ToList();

            // the window is widened by a day each side; the exact day is picked from each usage's own date
            var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

            var rows = new List<UsageComponentDto>();
            foreach (var component in metered)
            {
                decimal total = 0;
                var count = 0;
                for (var page = 1; ; page++)
                {
                    if (page > MaxUsagePages) throw new MaxioBillingException(502, "The usage is too large to total.");
                    var p = page;
                    var batch = await _gw.Read((o, t) => _gw.Client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(component!.ComponentId!.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = PerPage,
                    }, requestOptions: o, cancellationToken: t), token);
                    foreach (var item in batch)
                    {
                        var usage = item.Usage;
                        if (usage?.CreatedAt is null || DateOnly.FromDateTime(usage.CreatedAt.Value.DateTime) != day) continue;
                        total += ReadQuantity(usage.Quantity);
                        count++;
                    }
                    if (batch.Count < PerPage) break;
                }
                rows.Add(new UsageComponentDto(component!.ComponentId!.Value, component.ComponentHandle, component.Name, component.UnitName, total, count));
            }
            return new UsageDto(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), rows.Sum(r => r.Quantity), rows);
        });

    private static decimal ReadQuantity(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        throw new MaxioBillingException(502, "A usage quantity from the billing service could not be read.");
    }

    // ---- F10 next billing date (staff) -----------------------------------------------------

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) =>
        _gw.Bounded(MaxioGateway.ShortBudget, ct, async token =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new MaxioBillingException(400, "date must be a real calendar date written yyyy-MM-dd.");

            var sub = await LoadAsync(id, token);
            if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
                throw new MaxioBillingException(409, "Only an active or trialing subscription has a next billing date.");

            var offset = (sub.CurrentPeriodEndsAt ?? sub.CreatedAt)?.Offset ?? TimeSpan.Zero;
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (day <= today)
                throw new MaxioBillingException(422, "The next billing date must be in the future.");

            // noon on that date in the site's own time zone, so the date holds whatever the zone
            var noon = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

            bool Matches(Subscription s) =>
                (s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.ToOffset(offset).DateTime) == day)
                || (s.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.ToOffset(offset).DateTime) == day);

            await _gw.Claimed($"sub:{id}", token, () => _gw.WriteSettled<SubscriptionResponse, UpdateSubscriptionError>(
                (o, t) => _gw.Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = noon } },
                }, requestOptions: o, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Reasons(l.Errors) : null,
                SettleWith(id, Matches), token));

            // Maxio's answer omits next_billing_at, so read the subscription back and check the date took
            var after = await LoadAsync(id, token);
            if (!Matches(after))
                throw new MaxioBillingException(502, "The billing service did not confirm the new billing date.", true);
            return await DescribeAsync(after, token);
        });
}
