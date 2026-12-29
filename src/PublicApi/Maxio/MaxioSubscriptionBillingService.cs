using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscribe / switch / cancel against Maxio Advanced Billing (system of record).
/// Writes are read-first and sent once (retries off); concurrent copies of the same write take turns.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 5;
    private static readonly TimeSpan FlowBudget = TimeSpan.FromSeconds(45);

    // Writes are sent exactly once: the SDK must not resend them on 503 / timeouts.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _familyHandle;
    private readonly SubscriptionTurns _turns;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly SemaphoreSlim _concurrency = new(4, 4);   // Maxio asks for at most 4 concurrent calls

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        SubscriptionTurns turns,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _familyHandle = settings.Value.ProductFamilyHandle!;
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken ct)
    {
        using var flow = FlowTokens(ct, out var rt, out _);
        return await Guard(() => LoadPlansAsync(rt));
    }

    private async Task<PlanCatalog> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { truncated = true; break; }
            var batch = await Call(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + _familyHandle, Page = page, PerPage = PageSize },
                cancellationToken: ct), ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p?.Handle is null) continue;
                plans.Add(new SubscriptionPlan(p.Handle, p.Name ?? p.Handle, p.PriceInCents ?? 0, p.Interval,
                    p.IntervalUnit?.Value, p.RequireCreditCard == true));
            }
            if (batch.Count < PageSize) break;
        }
        return new PlanCatalog(plans, truncated);
    }

    private async Task<SubscriptionPlan> RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(HttpStatusCode.BadRequest, "A plan handle is required.");
        var catalog = await LoadPlansAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (catalog.Truncated)
            throw new BillingException(HttpStatusCode.ServiceUnavailable, "The plan catalog is too large to validate right now.");
        throw new BillingException(HttpStatusCode.BadRequest, $"Unknown plan '{handle}'.");
    }

    // ---------------------------------------------------------------- read

    public async Task<IReadOnlyList<SubscriptionView>> ListSubscriptionsAsync(BillingUser user, CancellationToken ct)
    {
        using var flow = FlowTokens(ct, out var rt, out _);
        return await Guard(async () =>
        {
            var customerId = await FindCustomerIdAsync(user.Id, rt);
            if (customerId is null) return (IReadOnlyList<SubscriptionView>)Array.Empty<SubscriptionView>();
            var subs = await ListSubsAsync(customerId.Value, rt);
            return subs.Select(ToView).ToList();
        });
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionView> SubscribeAsync(BillingUser user, string planHandle, CancellationToken ct)
    {
        using var flow = FlowTokens(ct, out var rt, out var wt);
        return await Guard(async () =>
        {
            var plan = await RequirePlanAsync(planHandle, rt);
            if (plan.RequiresPaymentMethod)
                throw new BillingException(HttpStatusCode.Conflict, "This plan requires a payment method, which is not supported here.");

            return await _turns.TakeAsync("user:" + user.Id, async () =>
            {
                var customerId = await EnsureCustomerAsync(user, rt, wt);

                var existing = FindLiveOnPlan(await ListSubsAsync(customerId, rt), plan.Handle);
                if (existing is not null)
                {
                    _logger.LogInformation("Subscribe repeat: user {UserId} already holds {Sub} on {Plan}", user.Id, existing.Id, plan.Handle);
                    return ToView(existing);
                }

                Subscription? created = null;
                try
                {
                    var resp = await Call(() => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                // Remittance (invoice-billed) collection: the plans take no card, so nothing is charged against a payment profile.
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                }
                            }
                        }, SendOnce, wt), wt);
                    created = resp.Subscription;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var translated = Translate(ex);
                    // Unknown outcome, or "already exists" style refusal: settle with one read.
                    if (IsUnknownOutcome(ex) || translated.Status == HttpStatusCode.UnprocessableEntity)
                    {
                        var again = FindLiveOnPlan(await ListSubsAsync(customerId, rt), plan.Handle);
                        if (again is not null) return ToView(again);
                    }
                    throw UnknownOrTranslated(ex, translated);
                }

                if (created?.Id is null)
                    throw new BillingException(HttpStatusCode.BadGateway, "Billing returned an unreadable answer; check my-subscriptions.");
                _logger.LogInformation("Subscribed user {UserId} to {Plan} as {Sub}", user.Id, plan.Handle, created.Id);
                return ToView(await ReadBackAsync(created, rt));
            }, ct);
        });
    }

    private async Task<int> EnsureCustomerAsync(BillingUser user, CancellationToken rt, CancellationToken wt)
    {
        var existing = await FindCustomerIdAsync(user.Id, rt);
        if (existing is not null) return existing.Value;

        var (first, last) = DeriveName(user);
        try
        {
            var resp = await Call(() => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = last,
                            Email = user.Email ?? user.UserName ?? user.Id,
                            Reference = user.Id,
                            Organization = user.Email ?? user.UserName,
                        }
                    }
                }, SendOnce, wt), wt);
            if (resp.Customer.Id is int id) return id;
            throw new BillingException(HttpStatusCode.BadGateway, "Billing returned an unreadable answer.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not BillingException)
        {
            var translated = Translate(ex);
            if (IsUnknownOutcome(ex) || translated.Status == HttpStatusCode.UnprocessableEntity)
            {
                var again = await FindCustomerIdAsync(user.Id, rt);
                if (again is not null) return again.Value;
            }
            throw UnknownOrTranslated(ex, translated);
        }
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionView> SwitchPlanAsync(BillingUser user, int subscriptionId, string planHandle, CancellationToken ct)
    {
        using var flow = FlowTokens(ct, out var rt, out var wt);
        return await Guard(async () =>
        {
            var plan = await RequirePlanAsync(planHandle, rt);
            await RequireOwnedAsync(user, subscriptionId, rt);

            return await _turns.TakeAsync("sub:" + subscriptionId, async () =>
            {
                var current = await ReadSubAsync(subscriptionId, rt);
                if (!IsLive(current)) throw new BillingException(HttpStatusCode.Conflict, "The subscription is not active.");
                if (current.Product?.Handle == plan.Handle) return ToView(current);

                try
                {
                    var resp = await Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                            }
                        }, SendOnce, wt), wt);
                    _logger.LogInformation("Switched {Sub} for user {UserId} to {Plan}", subscriptionId, user.Id, plan.Handle);
                    return ToView(await ReadBackAsync(resp.Subscription ?? current, rt));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var translated = Translate(ex);
                    if (IsUnknownOutcome(ex) || translated.Status == HttpStatusCode.UnprocessableEntity)
                    {
                        var again = await ReadSubAsync(subscriptionId, rt);
                        if (again.Product?.Handle == plan.Handle) return ToView(again);
                    }
                    throw UnknownOrTranslated(ex, translated);
                }
            }, ct);
        });
    }

    // ---------------------------------------------------------------- cancel

    public async Task<SubscriptionView> CancelAsync(BillingUser user, int subscriptionId, CancellationToken ct)
    {
        using var flow = FlowTokens(ct, out var rt, out var wt);
        return await Guard(async () =>
        {
            await RequireOwnedAsync(user, subscriptionId, rt);

            return await _turns.TakeAsync("sub:" + subscriptionId, async () =>
            {
                var current = await ReadSubAsync(subscriptionId, rt);
                if (current.State == SubscriptionState.Canceled) return ToView(current);

                try
                {
                    var resp = await Call(() => _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, wt), wt);
                    _logger.LogInformation("Canceled {Sub} for user {UserId}", subscriptionId, user.Id);
                    return ToView(await ReadBackAsync(resp.Subscription ?? current, rt));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var translated = Translate(ex);
                    if (IsUnknownOutcome(ex) || translated.Status is HttpStatusCode.UnprocessableEntity or HttpStatusCode.NotFound)
                    {
                        var again = await ReadSubAsync(subscriptionId, rt);
                        if (again.State == SubscriptionState.Canceled) return ToView(again);
                    }
                    throw UnknownOrTranslated(ex, translated);
                }
            }, ct);
        });
    }

    // ---------------------------------------------------------------- reads

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var resp = await Call(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), ct);
            return resp.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListSubsAsync(int customerId, CancellationToken ct)
    {
        var resp = await Call(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct), ct);
        return resp.Where(r => r.Subscription?.Id is not null).Select(r => r.Subscription!).ToList();
    }

    private async Task<Subscription> ReadSubAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var resp = await Call(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct), ct);
            return resp.Subscription ?? throw new BillingException(HttpStatusCode.BadGateway, "Billing returned an unreadable answer.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(HttpStatusCode.NotFound, "Subscription not found.");
        }
    }

    /// <summary>Confirms a write by reading the subscription back; falls back to the write's own answer.</summary>
    private async Task<Subscription> ReadBackAsync(Subscription written, CancellationToken rt)
    {
        try { return await ReadSubAsync(written.Id!.Value, rt); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Read-back failed after a successful write; using the write's answer ({Type})", ex.GetType().Name);
            return written;
        }
    }

    /// <summary>The subscription must belong to the caller's customer; otherwise 404 (never reveals existence).</summary>
    private async Task RequireOwnedAsync(BillingUser user, int subscriptionId, CancellationToken rt)
    {
        var customerId = await FindCustomerIdAsync(user.Id, rt);
        if (customerId is null || (await ListSubsAsync(customerId.Value, rt)).All(s => s.Id != subscriptionId))
            throw new BillingException(HttpStatusCode.NotFound, "Subscription not found.");
    }

    // ---------------------------------------------------------------- helpers

    private static bool IsLive(Subscription s) =>
        s.State is not null
        && s.State != SubscriptionState.Canceled
        && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate;

    private static Subscription? FindLiveOnPlan(IEnumerable<Subscription> subs, string handle) =>
        subs.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == handle);

    private static SubscriptionView ToView(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents,
        s.State?.Value,
        s.CurrentPeriodEndsAt,
        s.NextAssessmentAt,
        IsLive(s));

    /// <summary>Maxio requires first and last name; the Identity user only has a user name / email.</summary>
    private static (string First, string Last) DeriveName(BillingUser user)
    {
        var source = user.Email ?? user.UserName ?? user.Id;
        var local = source.Split('@')[0];
        var parts = local.Split(new[] { '.', ' ', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return (user.Id, user.Id);
        if (parts.Length == 1) return (parts[0], parts[0]);
        return (parts[0], string.Join(' ', parts.Skip(1)));
    }

    private CancellationTokenSource FlowTokens(CancellationToken requestAborted, out CancellationToken readToken, out CancellationToken writeToken)
    {
        // Reads stop when the caller hangs up; writes run on the budget alone so a hang-up never cuts one mid-flight.
        var budget = new CancellationTokenSource(FlowBudget);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, budget.Token);
        writeToken = budget.Token;
        readToken = linked.Token;
        return new CompositeCts(budget, linked);
    }

    private sealed class CompositeCts : CancellationTokenSource
    {
        private readonly IDisposable[] _inner;
        public CompositeCts(params IDisposable[] inner) { _inner = inner; }
        protected override void Dispose(bool disposing)
        {
            if (disposing) foreach (var d in _inner) d.Dispose();
            base.Dispose(disposing);
        }
    }

    private async Task<T> Call<T>(Func<Task<T>> call, CancellationToken ct)
    {
        await _concurrency.WaitAsync(ct);
        try { return await call(); }
        finally { _concurrency.Release(); }
    }

    private async Task<T> Guard<T>(Func<Task<T>> work)
    {
        try { return await work(); }
        catch (BillingException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is SdkException or InvalidOperationException)
        {
            throw UnknownOrTranslated(ex, Translate(ex));
        }
    }

    private static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException
        || (ex is ResponseDeserializationException rde && (int)rde.StatusCode is >= 200 and < 300);

    private BillingException UnknownOrTranslated(Exception ex, BillingException translated)
    {
        if (ex is BillingException b) return b;
        if (ex is SdkTimeoutException)
        {
            _logger.LogError("Maxio call timed out; outcome unknown ({Type})", ex.GetType().Name);
            return new BillingException(HttpStatusCode.GatewayTimeout, "Billing did not answer in time; the outcome is unknown. Check my-subscriptions.", ex);
        }
        if (IsUnknownOutcome(ex))
        {
            _logger.LogError("Maxio outcome unknown ({Type})", ex.GetType().Name);
            return new BillingException(HttpStatusCode.BadGateway, "The billing outcome is unknown. Check my-subscriptions.", ex);
        }
        if ((int)translated.Status >= 500) _logger.LogError(ex, "Maxio call failed with {Status}", (int)translated.Status);
        else _logger.LogWarning("Maxio refused the request: {Status} {Message}", (int)translated.Status, translated.Message);
        return translated;
    }

    /// <summary>Maps an SDK failure to a caller-safe status/message. 401/403/429 are OUR problem, not the caller's.</summary>
    private static BillingException Translate(Exception ex)
    {
        if (ex is BillingException b) return b;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e:
                return FromStatus(e.StatusCode, e.Error.TryGetErrorListResponseModel(out var l1) ? Join(l1) : null, ex);
            case ApiException<MigrateSubscriptionProductError> e:
                return FromStatus(e.StatusCode, e.Error.TryGetErrorListResponseModel(out var l2) ? Join(l2) : null, ex);
            case ApiException<CancelSubscriptionError> e:
                string? msg = null;
                if (e.Error.TryGetCancelSubscriptionErrorResponse(out var c))
                {
                    msg = c.Match(Join, s => s.Error, _ => null!);
                }
                return FromStatus(e.StatusCode, msg, ex);
            case ApiException<CreateCustomerError> e:
                return FromStatus(e.StatusCode, null, ex);
            case ApiException a:   // RawError cases, other typed errors, ResponseDeserializationException
                return FromStatus(a.StatusCode, null, ex);
            case SdkTimeoutException:
                return new BillingException(HttpStatusCode.GatewayTimeout, "Billing did not answer in time.", ex);
            default:
                return new BillingException(HttpStatusCode.BadGateway, "Billing is currently unavailable.", ex);
        }
    }

    private static string Join(ErrorListResponseModel m) => string.Join("; ", m.Errors.Take(5));

    private static BillingException FromStatus(HttpStatusCode status, string? detail, Exception inner)
    {
        var code = (int)status;
        if (code is 401 or 403) return new BillingException(HttpStatusCode.BadGateway, "Billing is currently unavailable.", inner);
        if (code == 429) return new BillingException(HttpStatusCode.ServiceUnavailable, "Billing is temporarily busy; try again shortly.", inner);
        if (code == 404) return new BillingException(HttpStatusCode.NotFound, "Not found.", inner);
        if (code == 422) return new BillingException(HttpStatusCode.UnprocessableEntity, Sanitize(detail) ?? "Billing rejected the request.", inner);
        if (code is >= 400 and < 500) return new BillingException(HttpStatusCode.BadRequest, "Billing rejected the request.", inner);
        return new BillingException(HttpStatusCode.BadGateway, "Billing is currently unavailable.", inner);
    }

    private static string? Sanitize(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : (s.Length > 300 ? s[..300] : s);
}
