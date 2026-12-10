using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, string? Brand, string? BrandHandle, int? Interval, string? IntervalUnit);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string? State, bool Paid, bool PaidCheckIncomplete,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, bool? CancelAtEndOfPeriod, long? BalanceInCents, IReadOnlyList<string>? Warnings = null);
public record UsageComponentDto(int ComponentId, string? Name, string? Handle, decimal Quantity, bool Truncated);
public record UsageDto(int SubscriptionId, string Date, decimal TotalQuantity, IReadOnlyList<UsageComponentDto> Components, bool Truncated);
public record BillingDateDto(int SubscriptionId, string NextBillingDate, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt);
public record CurrencyPriceDto(int PlanId, string Currency, double Price, string? FormattedPrice);

/// <summary>Single seam in front of the Maxio SDK: business rules, repeat-settling and error translation.</summary>
public sealed partial class MaxioGateway
{
    private const int ProductPageCap = 25, UsagePageCap = 50, InvoicePageCap = 10, PerPage = 200;
    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly ILogger<MaxioGateway> _log;
    private readonly TimeSpan _budget = TimeSpan.FromSeconds(40);

    public MaxioGateway(MaxioAdvancedBillingClient client, Converge converge, ILogger<MaxioGateway> log)
    {
        _client = client; _converge = converge; _log = log;
    }

    // ---------------------------------------------------------------- error boundary / budget

    /// <summary>Runs SDK work under the call budget and translates every SDK failure to a BillingException.</summary>
    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted, bool write = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(write ? CancellationToken.None : requestAborted);
        cts.CancelAfter(_budget);
        try { return await work(cts.Token); }
        catch (BillingException) { throw; }
        catch (ApiException ex) { throw Translate(ex); }
        catch (SdkTimeoutException ex)
        {
            _log.LogWarning(ex, "Maxio call timed out");
            throw new BillingException(503, "The billing system did not answer in time; please retry.", ex) { Retryable = true };
        }
        catch (SdkConnectionException ex)
        {
            _log.LogWarning(ex, "Maxio unreachable");
            throw new BillingException(503, "The billing system is unreachable; please retry.", ex) { Retryable = true };
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or not applied");
            throw new BillingException(502, "The billing system rejected our credentials.", ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            throw new BillingException(503, "The billing system did not answer in time; please retry.") { Retryable = true };
        }
    }

    private BillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var reason = Describe(ex) ?? $"The billing system answered HTTP {status}.";
        _log.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Reason}", status, ex.Method, ex.RequestUri?.AbsolutePath, reason);
        if (ex is ResponseDeserializationException)
            return status is >= 200 and < 300
                ? new BillingException(502, "The billing system returned a response that could not be processed.", ex)
                : new BillingException(status is >= 400 and < 500 && status is not (401 or 403 or 429) ? status : 502, "The billing system refused the request.", ex);
        return status switch
        {
            404 => new BillingException(404, "Not found in the billing system: " + reason, ex),
            401 or 403 => new BillingException(502, "The billing system rejected our credentials.", ex),
            429 => new BillingException(503, "The billing system is busy; please retry.", ex) { Retryable = true },
            >= 400 and < 500 => new BillingException(status, reason, ex) { Retryable = true },
            _ => new BillingException(502, "The billing system failed: " + reason, ex) { Retryable = true },
        };
    }

    private static string? List(ErrorListResponse1? l) => l is null ? null : string.Join("; ", l.Errors);
    private static string? Map(ErrorArrayMapResponse1? m) => m?.Errors is null ? null : string.Join("; ", m.Errors.Select(kv =>
        kv.Key + ": " + (kv.Value.ValueKind == JsonValueKind.Array
            ? string.Join(", ", kv.Value.EnumerateArray().Select(x => x.ToString()).Distinct())
            : kv.Value.ToString())));
    private static string? Json(object? o) => o is null ? null : JsonSerializer.Serialize(o);

    private static string? Describe(ApiException ex) => ex switch
    {
        ApiException<RawError> e => e.Error.ReadAsString(),
        ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var b) ? Json(b) : null,
        ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var b) ? List(b) : null,
        ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var b) ? List(b) : null,
        ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? List(b) : null,
        ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? List(b) : null,
        ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? List(b) : null,
        ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? List(b) : null,
        ApiException<InitiateDelayedCancellationError> e => e.Error.TryGetErrorListResponse1(out var b) ? List(b) : null,
        ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? List(b) : null,
        ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var b) ? List(b) : null,
        ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var b) ? Json(b) : null,
        ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) ? Map(b) : null,
        ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) ? Map(b) : null,
        _ => null,
    };

    private static bool IsNotFound(ApiException ex) => ex.StatusCode == HttpStatusCode.NotFound;

    // ---------------------------------------------------------------- customer

    private async Task<Customer> EnsureCustomer(string name, CancellationToken ct)
    {
        if (!name.Contains('@') || name.StartsWith('@') || name.EndsWith('@'))
            throw new BillingException(422, "Your user name is not an email address, so a billing customer cannot be created for it.");
        var local = name[..name.IndexOf('@')];
        var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : local;
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : first;
        return await _converge.Once("customer:" + name,
            async c =>
            {
                try { return (await _client.Customers.ReadCustomerByReference(new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = name }, cancellationToken: c)).Customer; }
                catch (ApiException<RawError> ex) when (IsNotFound(ex)) { return null; }
            },
            async c => (await _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = first, LastName = last, Email = name, Reference = name } },
            }, cancellationToken: c)).Customer,
            ct) ?? throw new BillingException(502, "The billing system returned no customer.");
    }

    // ---------------------------------------------------------------- plans

    private async Task<(List<Product> Offered, bool Truncated)> OfferedProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        var truncated = true;
        for (var page = 1; page <= ProductPageCap; page++)
        {
            var batch = await _client.Products.ListProducts(new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p is not null)!);
            if (batch.Count < PerPage) { truncated = false; break; }
        }
        // offered = not archived and no card needed (shoppers give no card details)
        return (all.Where(p => p.ArchivedAt is null && p.RequireCreditCard != true && !string.IsNullOrEmpty(p.Handle)).ToList(), truncated);
    }

    private static PlanDto ToPlan(Product p) => new(p.Id ?? 0, p.Handle!, p.Name ?? p.Handle!, p.PriceInCents ?? 0,
        p.ProductFamily?.Name, p.ProductFamily?.Handle, p.Interval, p.IntervalUnit?.Value);

    public Task<PlanListDto> ListPlans(CancellationToken ct) => Run(async c =>
    {
        var (offered, truncated) = await OfferedProducts(c);
        return new PlanListDto(offered.Select(ToPlan).ToList(), truncated);
    }, ct);

    private async Task<Product> RequireOffered(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (offered, _) = await OfferedProducts(ct);
        return offered.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))
            ?? throw new BillingException(422, $"'{handle}' is not a plan you can subscribe to.");
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task<Subscription> Load(string caller, int id, CancellationToken ct)
    {
        Subscription? sub;
        try { sub = (await _client.Subscriptions.ReadSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription; }
        catch (ApiException<RawError> ex) when (IsNotFound(ex)) { throw new BillingException(404, "Subscription not found."); }
        if (sub is null || !string.Equals(sub.Customer?.Reference, caller, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> Reload(int id, CancellationToken ct) =>
        (await _client.Subscriptions.ReadSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription
        ?? throw new BillingException(502, "The billing system returned no subscription.");

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct, IReadOnlyList<string>? warnings = null)
    {
        var (paid, incomplete) = await IsPaid(s, ct);
        return new SubscriptionDto(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.State?.Value, paid, incomplete,
            s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CancelAtEndOfPeriod, s.BalanceInCents, warnings);
    }

    private async Task<(bool Paid, bool Incomplete)> IsPaid(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is null)
        {
            _log.LogWarning("Subscription {Id} has no balance; treating as not paid", s.Id);
            return (false, false);
        }
        if (s.BalanceInCents > 0) return (false, false);
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        if (site?.RelationshipInvoicingEnabled != true) return (true, false);
        for (var page = 1; page <= InvoicePageCap; page++)
        {
            var resp = await _client.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
            { SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PerPage }, cancellationToken: ct);
            foreach (var inv in resp.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return (false, false);
            if (resp.Invoices.Count < PerPage) return (true, false);
        }
        return (true, true);
    }

    public Task<SubscriptionDto> Subscribe(string caller, string? planHandle, CancellationToken ct) => Run(async c =>
    {
        var plan = await RequireOffered(planHandle, c);
        var customer = await EnsureCustomer(caller, c);
        var customerId = customer.Id ?? throw new BillingException(502, "The billing system returned a customer without an id.");
        var key = $"sub:{caller}:{plan.Handle}";
        var site = (await _client.Sites.ReadSite(cancellationToken: c)).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var sub = await _converge.Once(key,
            async f =>
            {
                var list = await _client.Customers.ListCustomerSubscriptions(new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: f);
                var mine = list.Select(x => x.Subscription).Where(x => x is not null && x.Reference == key).ToList();
                var live = mine.FirstOrDefault(x => x!.State != SubscriptionState.Canceled && x.State != SubscriptionState.Expired);
                if (live is not null) return live;
                if (mine.Count > 0) throw new BillingException(409, "You already had a subscription to this plan and cancelled it; restart it instead.");
                return null;
            },
            async w => (await _client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle, CustomerId = customerId, PaymentCollectionMethod = method, Reference = key,
                    },
                },
            }, cancellationToken: w)).Subscription ?? throw new BillingException(502, "The billing system returned no subscription."),
            c);
        return await ToDto(sub, c);
    }, ct, write: true);

    public Task<SubscriptionDto> Get(string caller, int id, CancellationToken ct) => Run(async c => await ToDto(await Load(caller, id, c), c), ct);

    /// <summary>Applies a status change idempotently: already-done is success; on failure/unknown outcome re-read before failing.</summary>
    private async Task<SubscriptionDto> Settle(string caller, int id, Func<Subscription, bool> done, Func<Subscription, string?> refuse,
        Func<Subscription, CancellationToken, Task> act, CancellationToken ct)
    {
        var sub = await Load(caller, id, ct);
        if (done(sub)) return await ToDto(sub, ct);
        if (refuse(sub) is { } why) throw new BillingException(409, why);
        try { await act(sub, ct); }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException)
        {
            var now = await Reload(id, ct);
            if (done(now)) return await ToDto(now, ct);
            throw;
        }
        return await ToDto(await Reload(id, ct), ct);
    }

    private static bool Is(Subscription s, params SubscriptionState[] states) => s.State is { } st && states.Any(x => st == x);

    public Task<SubscriptionDto> Pause(string caller, int id, CancellationToken ct) => Run(c => Settle(caller, id,
        s => Is(s, SubscriptionState.OnHold),
        s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing) ? null : $"A subscription that is {s.State?.Value} cannot be paused.",
        async (s, f) => await _client.SubscriptionStatus.PauseSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: f),
        c), ct, write: true);

    public Task<SubscriptionDto> Resume(string caller, int id, CancellationToken ct) => Run(c => Settle(caller, id,
        s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing),
        s => Is(s, SubscriptionState.OnHold) ? null : $"A subscription that is {s.State?.Value} cannot be resumed.",
        async (s, f) => await _client.SubscriptionStatus.ResumeSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: f),
        c), ct, write: true);

    public Task<SubscriptionDto> Cancel(string caller, int id, bool atEndOfPeriod, CancellationToken ct) => Run(c => Settle(caller, id,
        s => atEndOfPeriod ? (s.CancelAtEndOfPeriod == true || s.DelayedCancelAt is not null || Is(s, SubscriptionState.Canceled)) : Is(s, SubscriptionState.Canceled),
        s => Is(s, SubscriptionState.Expired, SubscriptionState.FailedToCreate) ? $"A subscription that is {s.State?.Value} cannot be cancelled." : null,
        async (s, f) =>
        {
            if (atEndOfPeriod)
                await _client.SubscriptionStatus.InitiateDelayedCancellation(new MaxioAdvancedBilling.Requests.SubscriptionStatus.InitiateDelayedCancellationRequest { SubscriptionId = id }, cancellationToken: f);
            else
                await _client.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: f);
        }, c), ct, write: true);

    public Task<SubscriptionDto> Restart(string caller, int id, CancellationToken ct) => Run(c => Settle(caller, id,
        s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing) && s.CancelAtEndOfPeriod != true && s.DelayedCancelAt is null,
        s => Is(s, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded)
             || (Is(s, SubscriptionState.Active, SubscriptionState.Trialing) && (s.CancelAtEndOfPeriod == true || s.DelayedCancelAt is not null))
             ? null : $"A subscription that is {s.State?.Value} cannot be restarted.",
        async (s, f) =>
        {
            if (Is(s, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
                await _client.SubscriptionStatus.ReactivateSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: f);
            else
                await _client.SubscriptionStatus.CancelDelayedCancellation(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelDelayedCancellationRequest { SubscriptionId = id }, cancellationToken: f);
        }, c), ct, write: true);

    public Task<SubscriptionDto> Switch(string caller, int id, string? planHandle, CancellationToken ct) => Run(async c =>
    {
        var plan = await RequireOffered(planHandle, c);
        var sub = await Load(caller, id, c);
        var warnings = new List<string>();
        var needsReactivate = Is(sub, SubscriptionState.Canceled, SubscriptionState.TrialEnded, SubscriptionState.Unpaid);
        if (Is(sub, SubscriptionState.Expired, SubscriptionState.FailedToCreate))
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be switched.");
        var onTarget = sub.Product?.Handle == plan.Handle;
        try
        {
            if (!onTarget)
            {
                var sameFamily = sub.Product?.ProductFamily?.Id is { } f && f == plan.ProductFamily?.Id;
                if (!sameFamily) warnings.Add("The new plan is in a different brand: components, coupons and metered usage of the old plan do not carry over.");
                if (needsReactivate || !Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
                {
                    await _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    { SubscriptionId = id, Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } } }, cancellationToken: c);
                }
                else
                {
                    try
                    {
                        await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        { SubscriptionId = id, Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true } } }, cancellationToken: c);
                    }
                    catch (ApiException<MigrateSubscriptionProductError> ex) when ((int)ex.StatusCode == 422)
                    {
                        await _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                        { SubscriptionId = id, Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } } }, cancellationToken: c);
                    }
                }
            }
            if (needsReactivate)
            {
                var cur = onTarget ? sub : await Reload(id, c);
                if (Is(cur, SubscriptionState.Canceled, SubscriptionState.TrialEnded, SubscriptionState.Unpaid))
                {
                    try
                    {
                        await _client.SubscriptionStatus.ReactivateSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: c);
                    }
                    catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500)
                    {
                        var r = Describe(ex) ?? "refused";
                        throw new BillingException((int)ex.StatusCode == 422 ? 422 : 409,
                            $"The subscription is now on plan '{plan.Handle}' but could not be reactivated and is still {cur.State?.Value}: {r}", ex);
                    }
                }
            }
        }
        catch (SdkConnectionException)
        {
            var now = await Reload(id, c);
            if (now.Product?.Handle == plan.Handle && (!needsReactivate || Is(now, SubscriptionState.Active, SubscriptionState.Trialing)))
                return await ToDto(now, c, warnings);
            throw;
        }
        return await ToDto(await Reload(id, c), c, warnings);
    }, ct, write: true);

    // ---------------------------------------------------------------- usage

    public Task<UsageDto> Usage(string caller, int id, DateOnly day, CancellationToken ct) => Run(async c =>
    {
        await Load(caller, id, c);
        var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c);
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<UsageComponentDto>();
        foreach (var comp in comps.Select(x => x.Component).Where(x => x is { ComponentId: not null } && x.Kind == ComponentKind.MeteredComponent))
        {
            decimal total = 0;
            var truncated = true;
            for (var page = 1; page <= UsagePageCap; page++)
            {
                var batch = await _client.SubscriptionComponents.ListUsages(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(comp!.ComponentId!.Value),
                    SinceDate = since, UntilDate = until, Page = page, PerPage = PerPage,
                }, cancellationToken: c);
                foreach (var u in batch.Select(b => b.Usage).Where(u => u is not null))
                {
                    // until is inclusive of next-day midnight; keep only the picked calendar day (in the offset Maxio returned)
                    if (u!.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    total += Qty(u.Quantity);
                }
                if (batch.Count < PerPage) { truncated = false; break; }
            }
            result.Add(new UsageComponentDto(comp!.ComponentId!.Value, comp.Name, comp.ComponentHandle, total, truncated));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd"), result.Sum(r => r.Quantity), result, result.Any(r => r.Truncated));
    }, ct);

    private static decimal Qty(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }
}
