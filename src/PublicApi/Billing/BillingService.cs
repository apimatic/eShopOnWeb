using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the system of record). Every shopper operation on a subscription
/// is ownership-checked first; every failure surfaces as a <see cref="BillingException"/> (a 4xx with a reason,
/// or 502/503/504 when the provider cannot answer).
/// </summary>
public partial class BillingService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 50;
    private const int MaxUsagePages = 50;
    private const int MaxInvoicePages = 20;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(100);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient maxio, ClaimStore claims, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _claims = claims;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ───────────────────────── Plans ─────────────────────────

    public async Task<PlanListResponse> ListPlansAsync(CancellationToken requestAborted)
    {
        using var cts = Bounded(requestAborted);
        var (plans, truncated) = await LoadPlansAsync(cts.Token);
        return new PlanListResponse { Plans = plans.Select(ToPlanDto).ToList(), Truncated = truncated };
    }

    /// <summary>The set of plans this app offers: non-archived Maxio products.</summary>
    private async Task<(List<Product> Plans, bool Truncated)> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var current = page;
            var batch = await Call(() => _maxio.Products.ListProducts(
                new ListProductsRequest { Page = current, PerPage = PageSize }, cancellationToken: ct));
            plans.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt == null));
            if (batch.Count < PageSize)
            {
                return (plans, false);
            }
        }
        return (plans, true);
    }

    private async Task<Product> RequirePlanByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new BillingException(400, "A plan handle is required.");
        }
        var (plans, _) = await LoadPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        return plan ?? throw new BillingException(404, $"Plan '{handle}' is not one of the plans on offer.");
    }

    private static PlanDto ToPlanDto(Product p) => new()
    {
        PlanId = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Brand = p.ProductFamily?.Name,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value
    };

    // ───────────────────────── Subscribe ─────────────────────────

    public async Task<SubscriptionDto> SubscribeAsync(string? userName, string? planHandle, CancellationToken requestAborted)
    {
        var name = RequireUser(userName);
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;

        var plan = await RequirePlanByHandleAsync(planHandle, ct);
        var reference = ReferenceFor(name);

        await using var claim = await _claims.ClaimAsync("subscribe", $"{reference}|{plan.Handle}", ct);

        var customerId = await FindCustomerIdAsync(reference, ct) ?? await CreateCustomerAsync(name, reference, ct);

        // A shopper can hold several subscriptions, but not two live ones to the same plan.
        var existing = await Call(() => _maxio.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        if (existing.Any(s => s.Subscription?.Product?.Handle == plan.Handle
                              && s.Subscription.State != SubscriptionState.Canceled
                              && s.Subscription.State != SubscriptionState.Expired))
        {
            throw new BillingException(409, $"You already have a subscription to plan '{plan.Handle}'.");
        }

        var started = DateTimeOffset.UtcNow.AddMinutes(-1);
        var created = await CallSubscribe(plan.Handle!, customerId, CollectionMethod.Remittance, started, ct);
        return await ToDtoAsync(created, includePaid: true, ct);
    }

    private async Task<Subscription> CallSubscribe(string planHandle, int customerId, CollectionMethod method, DateTimeOffset started, CancellationToken ct)
    {
        Task<SubscriptionResponse> Send(CollectionMethod m) => _maxio.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = m
                    }
                }
            }, cancellationToken: ct);

        async Task<SubscriptionResponse?> Settle()
        {
            // The connection failed after the write may have landed: look for the subscription we were creating.
            var list = await _maxio.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
            return list.FirstOrDefault(s => s.Subscription?.Product?.Handle == planHandle
                                            && s.Subscription.State != SubscriptionState.Canceled
                                            && s.Subscription.CreatedAt >= started);
        }

        static string? Reason(CreateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null;

        try
        {
            var r = await Call<SubscriptionResponse, CreateSubscriptionError>(() => Send(method), Reason, Settle);
            return r.Subscription ?? throw new BillingException(502, "The billing provider returned no subscription.");
        }
        catch (BillingException e) when (e.StatusCode == 422 && method == CollectionMethod.Remittance
                                         && e.Message.Contains("collection", StringComparison.OrdinalIgnoreCase))
        {
            // Maxio refused the collection method (nothing was created): retry once as an invoice-style site.
            _logger.LogWarning("Maxio refused remittance collection; retrying once as invoice: {Reason}", e.Message);
            var r = await Call<SubscriptionResponse, CreateSubscriptionError>(() => Send(CollectionMethod.Invoice), Reason, Settle);
            return r.Subscription ?? throw new BillingException(502, "The billing provider returned no subscription.");
        }
    }

    // ───────────────────────── Customer / ownership ─────────────────────────

    private static string RequireUser(string? name) =>
        string.IsNullOrWhiteSpace(name) ? throw new BillingException(401, "You must be signed in.") : name.Trim();

    private static string ReferenceFor(string userName) => "eshop:" + userName.ToLowerInvariant();

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Call(() => _maxio.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
            return r.Customer.Id;
        }
        catch (BillingException e) when (e.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> CreateCustomerAsync(string userName, string reference, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new BillingException(400, "Your account has no e-mail address, which billing requires.");
        }

        await using var claim = await _claims.ClaimAsync("customer", reference, ct);
        // Another caller may have created the customer between our lookup and our claim.
        var already = await FindCustomerIdAsync(reference, ct);
        if (already.HasValue)
        {
            return already.Value;
        }

        var local = email.Split('@')[0];
        var created = await Call(() => _maxio.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = reference }
                }
            }, cancellationToken: ct),
            (CreateCustomerError e) => e.TryGetCustomerErrorResponse1(out _) ? "Maxio rejected the customer details." : null,
            async () =>
            {
                var id = await FindCustomerIdAsync(reference, ct);
                return id.HasValue ? await _maxio.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct) : null;
            });
        return created.Customer.Id ?? throw new BillingException(502, "The billing provider returned no customer id.");
    }

    /// <summary>Reads a subscription and proves it belongs to the signed-in shopper. Anything else is the same 404.</summary>
    private async Task<Subscription> OwnedSubscriptionAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var reference = ReferenceFor(userName);
        var customerId = await FindCustomerIdAsync(reference, ct) ?? throw NotFound();

        var sub = await ReadAsync(subscriptionId, ct);
        if (sub.Customer?.Id != customerId || !string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal))
        {
            throw NotFound();
        }
        return sub;
    }

    private static BillingException NotFound() => new(404, "Subscription not found.");

    private async Task<Subscription> ReadAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            return (await Call(() => _maxio.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct))).Subscription
                ?? throw NotFound();
        }
        catch (BillingException e) when (e.StatusCode == 404)
        {
            throw NotFound();
        }
    }

    // ───────────────────────── Subscription page ─────────────────────────

    public async Task<SubscriptionDto> GetSubscriptionAsync(string? userName, int subscriptionId, CancellationToken requestAborted)
    {
        var name = RequireUser(userName);
        using var cts = Bounded(requestAborted);
        var sub = await OwnedSubscriptionAsync(name, subscriptionId, cts.Token);
        return await ToDtoAsync(sub, includePaid: true, cts.Token);
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, bool includePaid, CancellationToken ct)
    {
        var dto = new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            NextBillingAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt
        };
        if (includePaid)
        {
            var (paid, due) = await ComputePaidAsync(s, ct);
            dto.Paid = paid;
            dto.BalanceDue = due;
        }
        return dto;
    }

    /// <summary>
    /// Paid = nothing owed: the subscription balance is not positive AND no open invoice has an amount due.
    /// An unknown balance is never treated as paid.
    /// </summary>
    private async Task<(bool Paid, decimal Due)> ComputePaidAsync(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is null)
        {
            throw new BillingException(502, "The billing provider did not report a balance for this subscription.");
        }
        var due = Math.Max(0, s.BalanceInCents.Value) / 100m;

        decimal openInvoices = 0;
        var complete = false;
        for (var page = 1; page <= MaxInvoicePages; page++)
        {
            var current = page;
            var resp = await Call(() => _maxio.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = s.Id,
                Status = InvoiceStatus.Open,
                Page = current,
                PerPage = PageSize
            }, cancellationToken: ct));
            foreach (var inv in resp.Invoices)
            {
                if (!string.IsNullOrWhiteSpace(inv.DueAmount))
                {
                    if (!decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
                    {
                        throw new BillingException(502, "The billing provider returned an unreadable invoice amount.");
                    }
                    openInvoices += Math.Max(0, amount);
                }
            }
            if (resp.Invoices.Count < PageSize)
            {
                complete = true;
                break;
            }
        }
        if (!complete)
        {
            throw new BillingException(502, "The amount owed could not be fully verified.");
        }
        var total = Math.Max(due, openInvoices);
        return (total <= 0, total);
    }

    // ───────────────────────── Pause / resume / cancel / restart ─────────────────────────

    public Task<SubscriptionDto> PauseAsync(string? userName, int id, CancellationToken ct) =>
        StatusChangeAsync(userName, id, ct, "pause",
            allowed: s => !(s == SubscriptionState.OnHold || s == SubscriptionState.Paused || s == SubscriptionState.Canceled
                            || s == SubscriptionState.Expired || s == SubscriptionState.AwaitingSignup || s == SubscriptionState.Pending
                            || s == SubscriptionState.FailedToCreate),
            send: t => Call(() => _maxio.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                (PauseSubscriptionError e) => ListReason(e.TryGetErrorListResponse1(out var l) ? l : null),
                Settled(id, t, s => s == SubscriptionState.OnHold)),
            refusal: "This subscription cannot be paused in its current state.");

    public Task<SubscriptionDto> ResumeAsync(string? userName, int id, CancellationToken ct) =>
        StatusChangeAsync(userName, id, ct, "resume",
            allowed: s => s == SubscriptionState.OnHold,
            send: t => Call(() => _maxio.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                (ResumeSubscriptionError e) => ListReason(e.TryGetErrorListResponse1(out var l) ? l : null),
                Settled(id, t, s => s != SubscriptionState.OnHold)),
            refusal: "Only a paused (on hold) subscription can be resumed. A cancelled subscription must be restarted.");

    public Task<SubscriptionDto> CancelAsync(string? userName, int id, CancellationToken ct) =>
        StatusChangeAsync(userName, id, ct, "cancel",
            allowed: s => s != SubscriptionState.Canceled && s != SubscriptionState.Expired,
            send: t => Call(() => _maxio.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                (CancelSubscriptionError e) => e.TryGetCancelSubscriptionErrorResponse(out _) ? "Maxio refused the cancellation." : null,
                Settled(id, t, s => s == SubscriptionState.Canceled)),
            refusal: "This subscription is already cancelled.");

    public Task<SubscriptionDto> RestartAsync(string? userName, int id, CancellationToken ct) =>
        StatusChangeAsync(userName, id, ct, "restart",
            allowed: s => s == SubscriptionState.Canceled || s == SubscriptionState.Unpaid || s == SubscriptionState.TrialEnded,
            send: t => Call(() => _maxio.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: t),
                (ReactivateSubscriptionError e) => ListReason(e.TryGetErrorListResponse1(out var l) ? l : null),
                Settled(id, t, s => s == SubscriptionState.Active || s == SubscriptionState.Trialing)),
            refusal: "Only a cancelled subscription can be restarted. A paused one must be resumed.");

    private async Task<SubscriptionDto> StatusChangeAsync(string? userName, int id, CancellationToken requestAborted, string action,
        Func<SubscriptionState?, bool> allowed, Func<CancellationToken, Task<SubscriptionResponse>> send, string refusal)
    {
        var name = RequireUser(userName);
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;

        var current = await OwnedSubscriptionAsync(name, id, ct);
        if (!allowed(current.State))
        {
            throw new BillingException(409, refusal);
        }

        await using var claim = await _claims.ClaimAsync("subop", id.ToString(CultureInfo.InvariantCulture), ct);
        var result = await send(ct);
        var sub = result.Subscription ?? throw new BillingException(502, "The billing provider returned no subscription.");
        _logger.LogInformation("Subscription {Id} {Action}: now {State}", id, action, sub.State?.Value);
        return await ToDtoAsync(sub, includePaid: true, ct);
    }

    private Func<Task<SubscriptionResponse?>> Settled(int id, CancellationToken ct, Func<SubscriptionState?, bool> done) =>
        async () =>
        {
            var r = await _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return done(r.Subscription?.State) ? r : null;
        };

    private static string? ListReason(ErrorListResponse1? l) => l is null ? null : string.Join("; ", l.Errors);

    // ───────────────────────── Switch plan ─────────────────────────

    public async Task<SubscriptionDto> SwitchPlanAsync(string? userName, int id, string? planHandle, CancellationToken requestAborted)
    {
        var name = RequireUser(userName);
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;

        var current = await OwnedSubscriptionAsync(name, id, ct);
        var target = await RequirePlanByHandleAsync(planHandle, ct);
        if (current.Product?.Handle == target.Handle)
        {
            throw new BillingException(409, "The subscription is already on that plan.");
        }

        await using var claim = await _claims.ClaimAsync("subop", id.ToString(CultureInfo.InvariantCulture), ct);

        var activeLike = current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing;
        SubscriptionResponse result;
        if (activeLike)
        {
            result = await Call(() => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = target.Handle }
                    }
                }, cancellationToken: ct),
                (MigrateSubscriptionProductError e) => ListReason(e.TryGetErrorListResponse1(out var l) ? l : null),
                SettledOnPlan(id, ct, target.Handle!));
        }
        else
        {
            // Migration refuses anything but active/trialing; a plain product update works in any state, cancelled included.
            result = await Call(() => _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = target.Handle }
                    }
                }, cancellationToken: ct),
                (UpdateSubscriptionError e) => ListReason(e.TryGetErrorListResponse1(out var l) ? l : null),
                SettledOnPlan(id, ct, target.Handle!));
        }

        var sub = result.Subscription ?? throw new BillingException(502, "The billing provider returned no subscription.");
        if (sub.Product?.Handle != target.Handle)
        {
            sub = await ReadAsync(id, ct);   // the response may predate the change
        }
        if (sub.Product?.Handle != target.Handle)
        {
            throw new BillingException(502, "The billing provider did not move the subscription to the requested plan.");
        }

        var dto = await ToDtoAsync(sub, includePaid: true, ct);
        if (current.Product?.ProductFamily?.Id != target.ProductFamily?.Id)
        {
            dto.Warnings.Add("The new plan is in a different brand: components and coupons from the old plan do not carry over.");
        }
        return dto;
    }

    private Func<Task<SubscriptionResponse?>> SettledOnPlan(int id, CancellationToken ct, string handle) =>
        async () =>
        {
            var r = await _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return r.Subscription?.Product?.Handle == handle ? r : null;
        };

    // ───────────────────────── Usage for a day ─────────────────────────

    public async Task<UsageResponse> UsageForDayAsync(string? userName, int id, string? date, CancellationToken requestAborted)
    {
        var name = RequireUser(userName);
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "The 'date' query parameter is required, as YYYY-MM-DD.");
        }
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;
        await OwnedSubscriptionAsync(name, id, ct);

        var components = await Call(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        var response = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var since = new DateTimeOffset(day, TimeSpan.Zero);
        var until = since.AddDays(1);

        foreach (var c in components.Select(x => x.Component).Where(c => c?.ComponentId != null
                     && (c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent)))
        {
            var componentId = c!.ComponentId!.Value;
            var dto = new ComponentUsageDto { ComponentId = componentId, Handle = c.ComponentHandle, Name = c.Name, Unit = c.UnitName };
            var done = false;
            for (var page = 1; page <= MaxUsagePages && !done; page++)
            {
                var current = page;
                var batch = await Call(() => _maxio.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    SinceDate = since,
                    UntilDate = until,
                    Page = current,
                    PerPage = PageSize
                }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    // until_date reaches the next midnight; keep only entries on the requested calendar day.
                    if (u.CreatedAt is { } at && at.Date != day.Date)
                    {
                        continue;
                    }
                    var q = QuantityOf(u.Quantity);
                    dto.Usages.Add(new UsageItemDto { Id = u.Id, Quantity = q, Memo = u.Memo, RecordedAt = u.CreatedAt });
                    dto.TotalQuantity += q;
                }
                done = batch.Count < PageSize;
            }
            dto.Truncated = !done;
            response.Truncated |= dto.Truncated;
            response.Components.Add(dto);
        }
        return response;
    }

    private static decimal QuantityOf(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q is null)
        {
            return 0;
        }
        if (q.TryGetInt(out var i))
        {
            return i;
        }
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }
        throw new BillingException(502, "The billing provider returned an unreadable usage quantity.");
    }
}
