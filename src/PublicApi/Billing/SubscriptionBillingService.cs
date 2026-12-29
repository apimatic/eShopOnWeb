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

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing is the system of record: the shopper's Maxio customer is found by
/// <c>reference</c> (= the token identity), and nothing about subscriptions is stored locally.
/// </summary>
public sealed class SubscriptionBillingService : ISubscriptionBilling
{
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    // Every write is sent exactly once: the SDK must never resend it.
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    // Fixed set of locks picked by the caller reference's hash; nothing is kept per user.
    private static readonly SemaphoreSlim[] Locks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return await Guard(() => ReadOfferedPlans(cts.Token));
    }

    private async Task<PlanList> ReadOfferedPlans(CancellationToken ct)
    {
        var plans = new List<PlanInfo>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);

            foreach (var item in products)
            {
                var p = item.Product;
                if (p.Handle is null || p.ArchivedAt is not null) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new PlanInfo(p.Handle, p.Name ?? p.Handle, cents, cents / 100m, p.Interval,
                    p.IntervalUnit?.Value));
            }

            if (products.Count < PerPage) break;
        }
        return new PlanList(plans, truncated);
    }

    private async Task<PlanInfo> RequireOfferedPlan(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "A plan handle is required.");
        var list = await ReadOfferedPlans(ct);
        var plan = list.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (list.Truncated)
            throw new BillingException(503, "The list of offered plans could not be read completely; try again later.");
        throw new BillingException(400, $"'{planHandle}' is not a plan offered by this shop.");
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionInfo> SubscribeAsync(BillingCaller caller, string planHandle, CancellationToken ct)
    {
        return await Guard(() => Turn(caller.Reference, async () =>
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(Budget);
            await RequireOfferedPlan(planHandle, readCts.Token);

            var customerId = await EnsureCustomer(caller, readCts.Token);

            // A repeat (double click): the caller already holds a live subscription to this plan.
            var existing = await FindLive(customerId, planHandle, readCts.Token);
            if (existing is not null) return existing;

            using var writeCts = new CancellationTokenSource(Budget);
            try
            {
                var created = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // Plans need no stored card: invoice-style collection avoids the "no payment method" refusal.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            }
                        }
                    }, WriteOnce, writeCts.Token);
                var info = ToInfo(created.Subscription);
                _logger.LogInformation("Subscribed customer {CustomerId} to {Plan} (subscription {Subscription})",
                    customerId, planHandle, info.Id);
                return info;
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                var found = await ReconcileAfterWrite(
                    () => FindLive(customerId, planHandle, CancellationToken.None), ex);
                return found;
            }
        }, ct));
    }

    // ---------------------------------------------------------------- read

    public async Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(BillingCaller caller, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return await Guard(async () =>
        {
            var customerId = await FindCustomerId(caller.Reference, cts.Token);
            if (customerId is null) return (IReadOnlyList<SubscriptionInfo>)Array.Empty<SubscriptionInfo>();
            var subs = await ReadSubscriptions(customerId.Value, cts.Token);
            return subs.Select(ToInfo).ToList();
        });
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionInfo> SwitchPlanAsync(BillingCaller caller, int subscriptionId, string planHandle, CancellationToken ct)
    {
        return await Guard(() => Turn(caller.Reference, async () =>
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(Budget);

            var sub = await RequireOwnSubscription(caller, subscriptionId, readCts.Token);
            await RequireOfferedPlan(planHandle, readCts.Token);

            if (IsLive(sub) && sub.Product?.Handle == planHandle) return ToInfo(sub); // repeat
            if (!IsLive(sub))
                throw new BillingException(409, "The subscription is not active and cannot be switched.");

            using var writeCts = new CancellationTokenSource(Budget);
            try
            {
                var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, WriteOnce, writeCts.Token);
                var info = ToInfo(migrated.Subscription);
                _logger.LogInformation("Switched subscription {Subscription} to {Plan}", subscriptionId, planHandle);
                return info;
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                return await ReconcileAfterWrite(async () =>
                {
                    var cid = await FindCustomerId(caller.Reference, CancellationToken.None);
                    if (cid is null) return null;
                    var s = (await ReadSubscriptions(cid.Value, CancellationToken.None))
                        .FirstOrDefault(x => x.Id == subscriptionId);
                    return s is not null && IsLive(s) && s.Product?.Handle == planHandle ? ToInfo(s) : null;
                }, ex);
            }
        }, ct));
    }

    // ---------------------------------------------------------------- cancel

    public async Task<SubscriptionInfo> CancelAsync(BillingCaller caller, int subscriptionId, CancellationToken ct)
    {
        return await Guard(() => Turn(caller.Reference, async () =>
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(Budget);

            var sub = await RequireOwnSubscription(caller, subscriptionId, readCts.Token);
            if (sub.State == SubscriptionState.Canceled) return ToInfo(sub); // repeat

            using var writeCts = new CancellationTokenSource(Budget);
            try
            {
                var canceled = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    WriteOnce, writeCts.Token);
                var info = ToInfo(canceled.Subscription);
                _logger.LogInformation("Canceled subscription {Subscription}", subscriptionId);
                return info;
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                return await ReconcileAfterWrite(async () =>
                {
                    var cid = await FindCustomerId(caller.Reference, CancellationToken.None);
                    if (cid is null) return null;
                    var s = (await ReadSubscriptions(cid.Value, CancellationToken.None))
                        .FirstOrDefault(x => x.Id == subscriptionId);
                    return s is not null && s.State == SubscriptionState.Canceled ? ToInfo(s) : null;
                }, ex);
            }
        }, ct));
    }

    // ---------------------------------------------------------------- customer helpers

    private async Task<int?> FindCustomerId(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(BillingCaller caller, CancellationToken ct)
    {
        var id = await FindCustomerId(caller.Reference, ct);
        if (id is not null) return id.Value;

        try
        {
            using var writeCts = new CancellationTokenSource(Budget);
            var created = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = caller.FirstName,
                            LastName = caller.LastName,
                            Email = caller.Email,
                            Reference = caller.Reference,
                        }
                    }
                }, WriteOnce, writeCts.Token);
            return created.Customer.Id
                ?? throw new BillingException(502, "The billing system returned a customer without an id.");
        }
        catch (Exception ex) when (IsUnknownOutcome(ex) || (ex is ApiException { StatusCode: HttpStatusCode.UnprocessableEntity }))
        {
            // Dropped call, or "already exists": the read settles it.
            var found = await FindCustomerId(caller.Reference, CancellationToken.None);
            if (found is not null) return found.Value;
            throw;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ReadSubscriptions(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Where(s => s.Subscription is not null).Select(s => s.Subscription!).ToList();
    }

    private async Task<SubscriptionInfo?> FindLive(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await ReadSubscriptions(customerId, ct);
        var match = subs.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle);
        return match is null ? null : ToInfo(match);
    }

    private async Task<Subscription> RequireOwnSubscription(BillingCaller caller, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerId(caller.Reference, ct);
        if (customerId is not null)
        {
            var sub = (await ReadSubscriptions(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (sub is not null) return sub;
        }
        throw new BillingException(404, "Subscription not found.");
    }

    // ---------------------------------------------------------------- mapping / state

    private static bool IsLive(Subscription s) =>
        !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired ||
          s.State == SubscriptionState.FailedToCreate);

    private static SubscriptionInfo ToInfo(Subscription? s)
    {
        if (s is null || s.Id is null)
            throw new BillingException(502, "The billing system returned an unreadable subscription.");
        var state = s.State?.Value ?? "unknown";
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0;
        var isActive = s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;
        return new SubscriptionInfo(s.Id.Value, s.Product?.Handle, s.Product?.Name, cents, cents / 100m, state,
            isActive, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    // ---------------------------------------------------------------- plumbing

    private static async Task<T> Turn<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = Locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)Locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    private static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException
        || ex is OperationCanceledException
        || (ex is ResponseDeserializationException rde && (int)rde.StatusCode is >= 200 and < 300);

    private async Task<SubscriptionInfo> ReconcileAfterWrite(Func<Task<SubscriptionInfo?>> read, Exception original)
    {
        _logger.LogError(original, "Outcome of a Maxio write is unknown; reading to reconcile");
        try
        {
            using var cts = new CancellationTokenSource(Budget);
            var found = await read();
            if (found is not null) return found;
        }
        catch (Exception readEx)
        {
            _logger.LogError(readEx, "Reconciliation read failed");
        }
        throw new BillingException(502, "The outcome of the request is unknown; check your subscriptions before retrying.", original);
    }

    /// <summary>One boundary: SDK failures become a BillingException with a caller-safe status and message.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (BillingException) { throw; }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var detail = Describe(ex);
            _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", status, ex.Method, ex.RequestUri?.AbsolutePath, detail);
            if (ex is ResponseDeserializationException && status is >= 200 and < 300)
                throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
            if (status is 401 or 403) throw new BillingException(502, "The billing system is unavailable.", ex);
            if (status == 429) throw new BillingException(503, "The billing system is temporarily unavailable.", ex);
            if (status is >= 400 and < 500)
                throw new BillingException(status == 404 ? 404 : status == 422 ? 422 : 400, detail ?? "The billing system refused the request.", ex);
            throw new BillingException(502, "The billing system failed to process the request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or unusable");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio call failed");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
        catch (OperationCanceledException ex) when (ex is not null)
        {
            throw new BillingException(504, "The request timed out.", ex);
        }
    }

    private static string? Describe(ApiException ex)
    {
        ErrorListResponseModel? list = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e: e.Error.TryGetErrorListResponseModel(out list); break;
            case ApiException<MigrateSubscriptionProductError> e: e.Error.TryGetErrorListResponseModel(out list); break;
        }
        if (list is not null && list.Errors.Count > 0) return string.Join("; ", list.Errors);
        return null;
    }
}
