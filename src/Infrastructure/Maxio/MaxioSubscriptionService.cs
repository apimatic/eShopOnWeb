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
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing. This is the only class that talks to the SDK.
/// Every write is sent once (retries off); a repeat is answered by a read of the user's live record.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 20;

    /// <summary>Shared by every write: the SDK must never resend it.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly StripedLocks _locks;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, StripedLocks locks,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _locks = locks;
        _logger = logger;
    }

    // One shared deadline per request: reads also stop when the caller disconnects, writes only on the budget.
    private sealed class Deadline : IDisposable
    {
        private readonly CancellationTokenSource _budget = new(CallBudget);
        private readonly CancellationTokenSource _read;
        public Deadline(CancellationToken caller) => _read = CancellationTokenSource.CreateLinkedTokenSource(caller, _budget.Token);
        public CancellationToken Read => _read.Token;
        public CancellationToken Write => _budget.Token;
        public void Dispose() { _read.Dispose(); _budget.Dispose(); }
    }

    // ---------------------------------------------------------------- plans

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        using var d = new Deadline(ct);
        return await Guard("list plans", () => LoadPlansAsync(d.Read));
    }

    private async Task<IReadOnlyList<SubscriptionPlan>> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlansPerPage,
                }, cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when ((int)ex.StatusCode == 404)
            {
                // The configured family does not exist: our misconfiguration, not the shopper's problem.
                throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "Subscription plans are not available.", ex);
            }

            foreach (var item in items)
            {
                var p = item.Product;
                if (p is null || p.ArchivedAt is not null || string.IsNullOrEmpty(p.Handle)) continue;
                plans.Add(new SubscriptionPlan(p.Handle, p.Name ?? p.Handle, p.PriceInCents ?? 0, p.Interval ?? 1,
                    p.IntervalUnit?.Value ?? "month", p.Description));
            }

            if (items.Count < PlansPerPage) return plans;
        }

        // Never hand back a partial plan list: it would make the offered-set check wrong.
        _logger.LogError("Maxio plan list exceeded {Pages} pages for the configured product family", MaxPlanPages);
        throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "Subscription plans are not available.");
    }

    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailureKind.InvalidRequest, "A plan handle is required.");
        var plans = await LoadPlansAsync(ct);
        return plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))
               ?? throw new SubscriptionException(SubscriptionFailureKind.InvalidRequest, "That plan is not offered.");
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionInfo> SubscribeAsync(SubscriptionUser user, string planHandle, CancellationToken ct)
    {
        using var d = new Deadline(ct);
        return await Guard("subscribe", async () =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, d.Read);
            // Two copies of one user's request take turns; the second finds the first one's record.
            return await _locks.RunAsync("user:" + user.UserId, async () =>
            {
                var customerId = await EnsureCustomerAsync(user, d);

                var existing = await FindLiveAsync(customerId, null, plan.Handle, d.Read);
                if (existing is not null) return existing;

                try
                {
                    var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                // No card is captured (plans need no payment method), so the balance is invoiced, not auto-charged.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    }, SendOnce, d.Write);

                    if (created.Subscription is { } s) return ToInfo(s);
                    return await ReconcileAsync(() => FindLiveAsync(customerId, null, plan.Handle, d.Read), "subscribe", null);
                }
                catch (Exception ex) when (IsAmbiguous(ex))
                {
                    return await ReconcileAsync(() => FindLiveAsync(customerId, null, plan.Handle, d.Read), "subscribe", ex);
                }
            }, d.Write);
        });
    }

    // ---------------------------------------------------------------- read

    public async Task<IReadOnlyList<SubscriptionInfo>> ListMineAsync(SubscriptionUser user, CancellationToken ct)
    {
        using var d = new Deadline(ct);
        return await Guard("list subscriptions", async () =>
        {
            var customerId = await FindCustomerIdAsync(user, d.Read);
            if (customerId is null) return Array.Empty<SubscriptionInfo>();
            var subs = await ListSubscriptionsAsync(customerId.Value, d.Read);
            return (IReadOnlyList<SubscriptionInfo>)subs.Select(ToInfo).ToList();
        });
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionInfo> SwitchPlanAsync(SubscriptionUser user, int subscriptionId, string planHandle, CancellationToken ct)
    {
        using var d = new Deadline(ct);
        return await Guard("switch plan", async () =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, d.Read);
            return await _locks.RunAsync("sub:" + subscriptionId, async () =>
            {
                var (customerId, owned) = await RequireOwnedAsync(user, subscriptionId, d.Read);

                if (IsLive(owned) && owned.Product?.Handle == plan.Handle) return ToInfo(owned);   // repeat
                if (!IsLive(owned))
                    throw new SubscriptionException(SubscriptionFailureKind.Rejected, "Only an active subscription can switch plan.");

                try
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                        },
                    }, SendOnce, d.Write);

                    if (migrated.Subscription is { } s) return ToInfo(s);
                    return await ReconcileAsync(() => FindLiveAsync(customerId, subscriptionId, plan.Handle, d.Read), "switch", null);
                }
                catch (Exception ex) when (IsAmbiguous(ex) || IsStatus(ex, 422))
                {
                    return await ReconcileAsync(() => FindLiveAsync(customerId, subscriptionId, plan.Handle, d.Read), "switch", ex);
                }
            }, d.Write);
        });
    }

    // ---------------------------------------------------------------- cancel

    public async Task<SubscriptionInfo> CancelAsync(SubscriptionUser user, int subscriptionId, CancellationToken ct)
    {
        using var d = new Deadline(ct);
        return await Guard("cancel", () => _locks.RunAsync("sub:" + subscriptionId, async () =>
        {
            var (customerId, owned) = await RequireOwnedAsync(user, subscriptionId, d.Read);
            if (owned.State == SubscriptionState.Canceled) return ToInfo(owned);   // repeat

            async Task<SubscriptionInfo?> Proof()
            {
                var s = (await ListSubscriptionsAsync(customerId, d.Read)).FirstOrDefault(x => x.Id == subscriptionId);
                return s is not null && s.State == SubscriptionState.Canceled ? ToInfo(s) : null;
            }

            try
            {
                var res = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, d.Write);
                if (res.Subscription is { } s) return ToInfo(s);
                return await ReconcileAsync(Proof, "cancel", null);
            }
            catch (Exception ex) when (IsAmbiguous(ex) || IsStatus(ex, 422))
            {
                return await ReconcileAsync(Proof, "cancel", ex);
            }
        }, d.Write));
    }

    // ---------------------------------------------------------------- customer

    private async Task<int?> FindCustomerIdAsync(SubscriptionUser user, CancellationToken ct)
    {
        try
        {
            var res = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = user.UserId }, cancellationToken: ct);
            return res.Customer.Id ?? throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing returned an unreadable customer.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Customer reference = user id, held once for good: a customer holding it is the answer.</summary>
    private async Task<int> EnsureCustomerAsync(SubscriptionUser user, Deadline d)
    {
        var found = await FindCustomerIdAsync(user, d.Read);
        if (found is not null) return found.Value;

        var local = user.Email.Contains('@') ? user.Email[..user.Email.IndexOf('@')] : user.Email;
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                        LastName = "(eShopOnWeb)",
                        Email = user.Email,
                        Reference = user.UserId,
                    },
                },
            }, SendOnce, d.Write);
            if (created.Customer.Id is { } id) return id;
        }
        catch (Exception ex) when (IsAmbiguous(ex) || IsStatus(ex, 422))
        {
            var again = await FindCustomerIdAsync(user, d.Read);
            if (again is not null) return again.Value;
            if (IsAmbiguous(ex)) throw Unknown("create customer", ex);
            throw;
        }

        var reread = await FindCustomerIdAsync(user, d.Read);
        return reread ?? throw Unknown("create customer", null);
    }

    // ---------------------------------------------------------------- shared reads

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var res = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        // A null envelope is a malformed answer: never skip silently.
        return res.Select(r => r.Subscription
            ?? throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing returned an unreadable subscription.")).ToList();
    }

    private async Task<(int CustomerId, Subscription Owned)> RequireOwnedAsync(SubscriptionUser user, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(user, ct)
                         ?? throw new SubscriptionException(SubscriptionFailureKind.NotFound, "Subscription not found.");
        var owned = (await ListSubscriptionsAsync(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId)
                    ?? throw new SubscriptionException(SubscriptionFailureKind.NotFound, "Subscription not found.");
        return (customerId, owned);
    }

    /// <summary>The user's live subscription on the plan (optionally the given id), matched on the fields sent.</summary>
    private async Task<SubscriptionInfo?> FindLiveAsync(int customerId, int? subscriptionId, string planHandle, CancellationToken ct)
    {
        var match = (await ListSubscriptionsAsync(customerId, ct)).FirstOrDefault(s =>
            (subscriptionId is null || s.Id == subscriptionId) && IsLive(s) && s.Product?.Handle == planHandle);
        return match is null ? null : ToInfo(match);
    }

    private async Task<SubscriptionInfo> ReconcileAsync(Func<Task<SubscriptionInfo?>> proof, string op, Exception? cause)
    {
        if (cause is not null)
            _logger.LogWarning("Maxio {Operation}: outcome unclear ({Reason}); reading back once", op, cause.GetType().Name);
        try
        {
            var match = await proof();
            if (match is not null) return match;
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Unknown(op, ex);
        }
        if (cause is null) throw Unknown(op, null);
        // No match: a refusal stands as the refusal; a dropped call stays unknown.
        if (IsAmbiguous(cause)) throw Unknown(op, cause);
        throw Translate(op, cause);
    }

    // ---------------------------------------------------------------- mapping

    private static bool IsLive(Subscription s) =>
        s.State is { } st && st != SubscriptionState.Canceled && st != SubscriptionState.Expired && st != SubscriptionState.FailedToCreate;

    private static SubscriptionInfo ToInfo(Subscription s) => new(
        s.Id ?? 0,
        s.State?.Value ?? "unknown",
        s.State is { } st && (st == SubscriptionState.Active || st == SubscriptionState.Trialing),
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents,
        s.NextAssessmentAt,
        s.CanceledAt);

    // A dropped connection / timeout / unreadable 2xx body: the write may have landed.
    private static bool IsAmbiguous(Exception ex) =>
        ex is SdkConnectionException || (ex is ResponseDeserializationException r && (int)r.StatusCode is >= 200 and < 300);

    private static bool IsStatus(Exception ex, int status) => ex is ApiException a && (int)a.StatusCode == status;

    private SubscriptionException Unknown(string op, Exception? inner)
    {
        _logger.LogError(inner, "Maxio {Operation}: outcome unknown", op);
        return new SubscriptionException(SubscriptionFailureKind.OutcomeUnknown,
            "The outcome of the request is unknown; check your subscriptions before retrying.", inner);
    }

    private async Task<T> Guard<T>(string op, Func<Task<T>> work)
    {
        var started = DateTime.UtcNow;
        try
        {
            var result = await work();
            _logger.LogInformation("Maxio {Operation} succeeded in {Ms} ms", op, (int)(DateTime.UtcNow - started).TotalMilliseconds);
            return result;
        }
        catch (SubscriptionException) { throw; }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(op, ex);
        }
    }

    private SubscriptionException Translate(string op, Exception ex)
    {
        switch (ex)
        {
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio {Operation} timed out", op);
                return new SubscriptionException(SubscriptionFailureKind.Timeout, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {Operation} unreachable", op);
                return new SubscriptionException(SubscriptionFailureKind.Unavailable, "The billing system is unavailable.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                var detail = Describe(api);
                if (status == 422)
                {
                    _logger.LogWarning("Maxio {Operation} refused with 422: {Detail}", op, detail);
                    return new SubscriptionException(SubscriptionFailureKind.Rejected,
                        string.IsNullOrEmpty(detail) ? "The billing system refused the request." : detail, ex);
                }
                // 401/403 = our credentials, 429 = our quota, 5xx = provider, unreadable body: none is the caller's fault.
                _logger.LogError(ex, "Maxio {Operation} failed with status {Status}", op, status);
                return new SubscriptionException(SubscriptionFailureKind.Unavailable, "The billing system is unavailable.", ex);
            default:
                _logger.LogError(ex, "Maxio {Operation} failed", op);
                return new SubscriptionException(SubscriptionFailureKind.Unavailable, "The billing system is unavailable.", ex);
        }
    }

    /// <summary>Provider error strings only (never request bodies or secrets).</summary>
    private static string Describe(ApiException ex)
    {
        IReadOnlyList<string>? errors = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var l1):
                errors = l1.Errors; break;
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var l2):
                errors = l2.Errors; break;
            case ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out var u):
                if (u.TryGetErrorListResponseModel(out var l3)) errors = l3.Errors;
                else if (u.TryGetSingleErrorResponseModel(out var one)) errors = new[] { one.Error };
                break;
        }
        return errors is null ? "" : string.Join("; ", errors);
    }
}
