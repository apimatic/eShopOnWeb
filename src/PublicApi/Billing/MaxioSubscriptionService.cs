using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio-backed subscription billing. Maxio is the system of record: nothing is stored locally.
/// Every write is settled against Maxio (read before, read again after a refusal or dropped call),
/// so repeats and races yield one provider write and the same success for every caller.
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-user:";
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);

    // Writes are never resent by the SDK; outcome is settled by reading.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    // Striped per-shopper gate (no per-user memory): serialises read-then-write for one shopper in this process.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanCatalog> GetPlansAsync(CancellationToken ct) =>
        Run("plans", ct, linkCaller: true, async token => await ReadPlansAsync(token));

    private async Task<PlanCatalog> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanView>();
        var page = 1;
        for (; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = PlanPageSize,
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null) continue;
                plans.Add(new PlanView(p.Handle, p.Name, p.PriceInCents, Dollars(p.PriceInCents), p.Interval,
                    p.IntervalUnit?.Value));
            }

            if (items.Count < PlanPageSize)
                return new PlanCatalog(plans, true, null);
        }

        return new PlanCatalog(plans, false, page);
    }

    private async Task<string> RequirePlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var catalog = await ReadPlansAsync(ct);
        var match = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (match is not null) return match.Handle;
        if (!catalog.IsComplete)
            throw new BillingException(502, "The plan catalog could not be read completely; try again.");
        throw new BillingException(404, "Unknown subscription plan.");
    }

    // ---------------------------------------------------------------- reads

    public Task<IReadOnlyList<SubscriptionView>> GetMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Run("my-subscriptions", ct, linkCaller: true, async token =>
        {
            var customerId = await FindCustomerAsync(userName, token);
            if (customerId is null) return (IReadOnlyList<SubscriptionView>)Array.Empty<SubscriptionView>();
            var subs = await ListOwnAsync(customerId.Value, token);
            return subs.Select(ToView).ToList();
        });

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionView> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Run("subscribe", ct, linkCaller: false, async token =>
        {
            using var gate = await EnterGateAsync(userName, token);
            var handle = await RequirePlanAsync(planHandle, token);
            var customerId = await EnsureCustomerAsync(userName, token);

            var existing = FindLive(await ListOwnAsync(customerId, token), handle);
            if (existing is not null) return ToView(existing);

            try
            {
                var created = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            }
                        }
                    }, NoRetry, token);
                var sub = created.Subscription ?? throw Unreadable();
                _logger.LogInformation("maxio subscribe ok customer={CustomerId} subscription={SubscriptionId} plan={Plan} state={State}",
                    customerId, sub.Id, handle, sub.State?.Value);
                return ToView(sub);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                var errors = ex.Error.TryGetErrorListResponseModel(out var list) ? list.Errors : null;
                return await SettleSubscribeAsync(customerId, handle, ex, errors);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                return await SettleSubscribeAsync(customerId, handle, ex, null);
            }
        });

    private async Task<SubscriptionView> SettleSubscribeAsync(int customerId, string handle, Exception cause,
        IReadOnlyList<string>? errors)
    {
        using var settle = new CancellationTokenSource(SettleBudget);
        try
        {
            var found = FindLive(await ListOwnAsync(customerId, settle.Token), handle);
            if (found is not null)
            {
                _logger.LogWarning("maxio subscribe settled by read after {Cause}", cause.GetType().Name);
                return ToView(found);
            }
        }
        catch (Exception readEx) when (readEx is SdkException or BillingException) { }
        throw Translate(cause, errors);
    }

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionView> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run("switch", ct, linkCaller: false, async token =>
        {
            using var gate = await EnterGateAsync(userName, token);
            var handle = await RequirePlanAsync(planHandle, token);
            var customerId = await FindCustomerAsync(userName, token)
                             ?? throw new BillingException(404, "Subscription not found.");
            var own = (await ListOwnAsync(customerId, token)).FirstOrDefault(s => s.Id == subscriptionId)
                      ?? throw new BillingException(404, "Subscription not found.");

            if (IsLive(own) && own.Product?.Handle == handle) return ToView(own);
            if (!IsLive(own))
                throw new BillingException(409, "The subscription is not active and cannot be switched.");

            try
            {
                var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true }
                        }
                    }, NoRetry, token);
                var sub = migrated.Subscription ?? throw Unreadable();
                _logger.LogInformation("maxio switch ok subscription={SubscriptionId} plan={Plan}", subscriptionId, handle);
                return ToView(sub);
            }
            catch (ApiException<MigrateSubscriptionProductError> ex)
            {
                var errors = ex.Error.TryGetErrorListResponseModel(out var list) ? list.Errors : null;
                return await SettleSwitchAsync(customerId, subscriptionId, handle, ex, errors);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                return await SettleSwitchAsync(customerId, subscriptionId, handle, ex, null);
            }
        });

    private async Task<SubscriptionView> SettleSwitchAsync(int customerId, int subscriptionId, string handle,
        Exception cause, IReadOnlyList<string>? errors)
    {
        using var settle = new CancellationTokenSource(SettleBudget);
        try
        {
            var found = (await ListOwnAsync(customerId, settle.Token))
                .FirstOrDefault(s => s.Id == subscriptionId && IsLive(s) && s.Product?.Handle == handle);
            if (found is not null)
            {
                _logger.LogWarning("maxio switch settled by read after {Cause}", cause.GetType().Name);
                return ToView(found);
            }
        }
        catch (Exception readEx) when (readEx is SdkException or BillingException) { }
        throw Translate(cause, errors);
    }

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionView> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Run("cancel", ct, linkCaller: false, async token =>
        {
            using var gate = await EnterGateAsync(userName, token);
            var customerId = await FindCustomerAsync(userName, token)
                             ?? throw new BillingException(404, "Subscription not found.");
            var own = (await ListOwnAsync(customerId, token)).FirstOrDefault(s => s.Id == subscriptionId)
                      ?? throw new BillingException(404, "Subscription not found.");

            if (IsEnded(own)) return ToView(own);

            try
            {
                var canceled = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, token);
                var sub = canceled.Subscription ?? throw Unreadable();
                _logger.LogInformation("maxio cancel ok subscription={SubscriptionId} state={State}", subscriptionId, sub.State?.Value);
                return ToView(sub);
            }
            catch (Exception ex) when (ex is ApiException or SdkConnectionException)
            {
                using var settle = new CancellationTokenSource(SettleBudget);
                try
                {
                    var found = (await ListOwnAsync(customerId, settle.Token)).FirstOrDefault(s => s.Id == subscriptionId);
                    if (found is not null && IsEnded(found))
                    {
                        _logger.LogWarning("maxio cancel settled by read after {Cause}", ex.GetType().Name);
                        return ToView(found);
                    }
                }
                catch (Exception readEx) when (readEx is SdkException or BillingException) { }
                throw Translate(ex, null);
            }
        });

    // ---------------------------------------------------------------- customer

    private static string ReferenceFor(string userName) => CustomerReferencePrefix + userName.Trim().ToLowerInvariant();

    private async Task<int?> FindCustomerAsync(string userName, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = ReferenceFor(userName) }, cancellationToken: ct);
            return found.Customer.Id;
        }
        catch (ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(userName, ct);
        if (existing is not null) return existing.Value;

        var (first, last, email) = NameParts(userName);
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = last,
                            Email = email,
                            Reference = ReferenceFor(userName),
                        }
                    }
                }, NoRetry, ct);
            return created.Customer.Id ?? throw Unreadable();
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException)
        {
            // Lost a race / dropped call: the customer may exist now.
            using var settle = new CancellationTokenSource(SettleBudget);
            try
            {
                var again = await FindCustomerAsync(userName, settle.Token);
                if (again is not null) return again.Value;
            }
            catch (Exception readEx) when (readEx is SdkException or BillingException) { }
            throw Translate(ex, null);
        }
    }

    private static (string First, string Last, string Email) NameParts(string userName)
    {
        var name = userName.Trim();
        var local = name.Contains('@') ? name[..name.IndexOf('@')] : name;
        var pieces = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var first = pieces.Length > 0 ? pieces[0] : name;
        var last = pieces.Length > 1 ? string.Join(' ', pieces.Skip(1)) : first;
        return (first, last, name);
    }

    // ---------------------------------------------------------------- helpers

    private async Task<List<Subscription>> ListOwnAsync(int customerId, CancellationToken ct)
    {
        var all = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return all.Select(r => r.Subscription)
            .Where(s => s is { Id: not null, Product: not null }
                        && string.Equals(s.Product.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.Ordinal))
            .Select(s => s!)
            .ToList();
    }

    private static bool IsLive(Subscription s)
    {
        var st = s.State;
        return st is not null && (st == SubscriptionState.Active || st == SubscriptionState.Trialing
                                  || st == SubscriptionState.Assessing || st == SubscriptionState.PastDue
                                  || st == SubscriptionState.SoftFailure);
    }

    private static bool IsEnded(Subscription s) =>
        s.State is not null && (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired);

    private static Subscription? FindLive(IEnumerable<Subscription> subs, string handle) =>
        subs.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == handle);

    private static decimal? Dollars(long? cents) => cents is null ? null : cents.Value / 100m;

    private static SubscriptionView ToView(Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents;
        return new SubscriptionView(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, cents, Dollars(cents),
            s.State?.Value ?? "unknown", s.NextAssessmentAt, s.CurrentPeriodEndsAt);
    }

    private static BillingException Unreadable() =>
        new(502, "Maxio returned a response that could not be processed.");

    private static bool IsUnknownOutcome(Exception ex) => ex is SdkConnectionException or ResponseDeserializationException or OperationCanceledException;

    private static async Task<IDisposable> EnterGateAsync(string userName, CancellationToken ct)
    {
        var gate = Gates[(uint)StringComparer.Ordinal.GetHashCode(userName.ToLowerInvariant()) % (uint)Gates.Length];
        await gate.WaitAsync(ct);
        return new GateRelease(gate);
    }

    private sealed class GateRelease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    /// <summary>One budget for the whole handler; a write never runs on the caller's abort token.</summary>
    private async Task<T> Run<T>(string operation, CancellationToken caller, bool linkCaller, Func<CancellationToken, Task<T>> body)
    {
        using var cts = linkCaller ? CancellationTokenSource.CreateLinkedTokenSource(caller) : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested && linkCaller)
        {
            throw;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            var mapped = Translate(ex, null);
            _logger.Log(mapped.StatusCode >= 500 ? LogLevel.Error : LogLevel.Warning, ex,
                "maxio {Operation} failed -> {Status}", operation, mapped.StatusCode);
            throw mapped;
        }
    }

    /// <summary>The one place SDK failures become caller-facing outcomes.</summary>
    private static BillingException Translate(Exception ex, IReadOnlyList<string>? errors)
    {
        switch (ex)
        {
            case BillingException b:
                return b;
            case SdkTimeoutException:
            case OperationCanceledException:
                return new BillingException(504, "Maxio did not answer in time; the outcome is unknown, please retry.", inner: ex);
            case SdkConnectionException:
                return new BillingException(502, "Maxio is unreachable.", inner: ex);
            case AuthSchemeException:
                return new BillingException(500, "Billing is misconfigured.", inner: ex);
            case ResponseDeserializationException rd:
                return rd.StatusCode is >= (HttpStatusCode)200 and < (HttpStatusCode)300
                    ? new BillingException(502, "Maxio returned a response that could not be processed.", inner: ex)
                    : FromStatus(rd.StatusCode, errors, ex);
            case ApiException api:
                return FromStatus(api.StatusCode, errors, ex);
            default:
                return new BillingException(500, "Unexpected billing error.", inner: ex);
        }
    }

    private static BillingException FromStatus(HttpStatusCode status, IReadOnlyList<string>? errors, Exception ex)
    {
        var msgs = errors is { Count: > 0 } ? errors : null;
        switch ((int)status)
        {
            case 404:
                return new BillingException(404, "Not found.", inner: ex);
            case 401:
            case 403:
                return new BillingException(500, "Billing is misconfigured.", inner: ex);
            case 429:
                return new BillingException(503, "Billing is temporarily busy; retry shortly.", inner: ex) { RetryAfterSeconds = 5 };
            case 400:
            case 422:
                return new BillingException(422, msgs is null ? "Maxio rejected the request." : string.Join(" ", msgs), msgs, ex);
            case 409:
                return new BillingException(409, "Conflict with the current subscription state.", msgs, ex);
            default:
                return new BillingException(502, "Maxio request failed.", inner: ex);
        }
    }
}
