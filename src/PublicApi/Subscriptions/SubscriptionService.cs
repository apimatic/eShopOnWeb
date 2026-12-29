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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Maxio-backed subscription operations. Maxio is the system of record: nothing is stored locally.
/// Every write is sent exactly once (retries off); duplicates, races and dropped calls are settled by reading
/// what the user holds at Maxio.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private const string ReferencePrefix = "eshop-";

    /// <summary>Total budget for one endpoint call (all Maxio calls in it).</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    /// <summary>Shared retries-off options passed to every write (each non-GET call).</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    // Striped per-user locks: no per-user state kept in memory.
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanCatalog> ListPlansAsync(CancellationToken ct) =>
        Bounded(ct, write: false, token => ReadPlansAsync(token));

    private async Task<PlanCatalog> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanInfo>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var items = await Call("list plans", () => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct));

            foreach (var item in items)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle)) continue;
                plans.Add(new PlanInfo(p.Handle, p.Name, p.Description, p.PriceInCents,
                    p.PriceInCents is null ? null : p.PriceInCents / 100m, p.Interval, p.IntervalUnit?.Value));
            }

            if (items.Count < PageSize) break;
            if (page >= MaxPages) { truncated = true; break; }
        }
        return new PlanCatalog(plans, truncated);
    }

    /// <summary>Invariant: a caller-supplied plan handle must be one the plans listing offers.</summary>
    private async Task EnsureOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailure.BadRequest, "planHandle is required.");
        var catalog = await ReadPlansAsync(ct);
        // A truncated listing is partial: fail closed rather than accept from an incomplete set.
        if (!catalog.Plans.Any(p => p.Handle == planHandle))
            throw new SubscriptionException(SubscriptionFailure.BadRequest, $"'{planHandle}' is not an available plan.");
    }

    // ---------------------------------------------------------------- subscribe

    public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Bounded(ct, write: true, async token =>
        {
            await EnsureOfferedPlanAsync(planHandle, token);
            return await WithUserLock(userName, token, async () =>
            {
                var customerId = await EnsureCustomerAsync(userName, token);

                var held = await FindLiveOnPlanAsync(customerId, planHandle, token);
                if (held is not null)
                {
                    _logger.LogInformation("Subscribe: user already holds plan {Plan} (subscription {Id})", planHandle, held.Id);
                    return new SubscribeResult(held, false);
                }

                try
                {
                    var response = await Call("create subscription", () => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    PaymentCollectionMethod = CollectionMethod.Remittance, // invoice-based: no card capture needed
                                },
                            },
                        }, SendOnce, CancellationToken.None), write: true, detail: DescribeErrorList);
                    var created = ToInfo(response.Subscription!);
                    _logger.LogInformation("Subscribe: created subscription {Id} on {Plan}", created.Id, planHandle);
                    return new SubscribeResult(created, true);
                }
                catch (SubscriptionException ex) when (ex.OutcomeUnsettled)
                {
                    var settled = await FindLiveOnPlanAsync(customerId, planHandle, token);
                    if (settled is null) throw;
                    _logger.LogWarning(ex, "Subscribe: write outcome unknown; settled by read as subscription {Id}", settled.Id);
                    return new SubscribeResult(settled, true);
                }
            });
        });

    // ---------------------------------------------------------------- read mine

    public Task<IReadOnlyList<SubscriptionInfo>> ListMineAsync(string userName, CancellationToken ct) =>
        Bounded<IReadOnlyList<SubscriptionInfo>>(ct, write: false, async token =>
        {
            var customerId = await FindCustomerIdAsync(userName, token);
            if (customerId is null) return Array.Empty<SubscriptionInfo>();
            return await ListSubscriptionsAsync(customerId.Value, token);
        });

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionInfo> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Bounded(ct, write: true, async token =>
        {
            await EnsureOfferedPlanAsync(planHandle, token);
            return await WithUserLock(userName, token, async () =>
            {
                var current = await GetOwnedAsync(userName, subscriptionId, token);
                if (!IsLive(current.State))
                    throw new SubscriptionException(SubscriptionFailure.Conflict, "The subscription is no longer active.");
                if (current.PlanHandle == planHandle)
                    return current; // already on the requested plan: same success, no write

                try
                {
                    var response = await Call("switch plan", () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                            },
                        }, SendOnce, CancellationToken.None), write: true, detail: DescribeErrorList);
                    var info = ToInfo(response.Subscription!);
                    _logger.LogInformation("Switch: subscription {Id} moved to {Plan}", subscriptionId, planHandle);
                    return info;
                }
                catch (SubscriptionException ex) when (ex.OutcomeUnsettled)
                {
                    var settled = await GetOwnedAsync(userName, subscriptionId, token);
                    if (settled.PlanHandle != planHandle) throw;
                    _logger.LogWarning(ex, "Switch: write outcome unknown; settled by read");
                    return settled;
                }
            });
        });

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionInfo> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Bounded(ct, write: true, token => WithUserLock(userName, token, async () =>
        {
            var current = await GetOwnedAsync(userName, subscriptionId, token);
            if (!IsLive(current.State)) return current; // already ended: same success, no write

            try
            {
                var response = await Call("cancel subscription", () => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, CancellationToken.None),
                    write: true);
                var info = ToInfo(response.Subscription!);
                _logger.LogInformation("Cancel: subscription {Id} is now {State}", subscriptionId, info.State);
                return info;
            }
            catch (SubscriptionException ex) when (ex.OutcomeUnsettled)
            {
                var settled = await GetOwnedAsync(userName, subscriptionId, token);
                if (IsLive(settled.State)) throw;
                _logger.LogWarning(ex, "Cancel: write outcome unknown; settled by read");
                return settled;
            }
        }));

    // ---------------------------------------------------------------- customer

    /// <summary>The Maxio customer reference for an eShop user: deterministic, so no local mapping is stored.</summary>
    public static string ReferenceFor(string userName) => ReferencePrefix + userName.Trim().ToLowerInvariant();

    private async Task<int?> FindCustomerIdAsync(string userName, CancellationToken ct)
    {
        try
        {
            var response = await Call("read customer", () => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = ReferenceFor(userName) }, cancellationToken: ct),
                notFoundIsOk: true);
            return response.Customer.Id;
        }
        catch (SubscriptionException ex) when (ex.Failure == SubscriptionFailure.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(userName, ct);
        if (existing is not null) return existing.Value;

        var email = userName.Trim();
        if (!email.Contains('@'))
            throw new SubscriptionException(SubscriptionFailure.BadRequest, "The account needs an email-style user name to subscribe.");
        var local = email[..email.IndexOf('@')];

        try
        {
            var created = await Call("create customer", () => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = ReferenceFor(userName),
                        },
                    },
                }, SendOnce, CancellationToken.None), write: true);
            _logger.LogInformation("Created Maxio customer {CustomerId}", created.Customer.Id);
            return created.Customer.Id ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Maxio returned a customer without an id.");
        }
        catch (SubscriptionException ex) when (ex.OutcomeUnsettled)
        {
            var settled = await FindCustomerIdAsync(userName, ct);
            if (settled is null) throw;
            _logger.LogWarning(ex, "Customer create outcome unknown; settled by read");
            return settled.Value;
        }
    }

    // ---------------------------------------------------------------- subscriptions reads

    private async Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await Call("list subscriptions", () => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        return list.Where(s => s.Subscription is not null).Select(s => ToInfo(s.Subscription!)).ToList();
    }

    private async Task<SubscriptionInfo?> FindLiveOnPlanAsync(int customerId, string planHandle, CancellationToken ct) =>
        (await ListSubscriptionsAsync(customerId, ct)).FirstOrDefault(s => s.PlanHandle == planHandle && IsLive(s.State));

    /// <summary>Invariant: a subscription id is only acted on if it belongs to the caller's customer.</summary>
    private async Task<SubscriptionInfo> GetOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(userName, ct);
        var match = customerId is null ? null : (await ListSubscriptionsAsync(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
        return match ?? throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    // ---------------------------------------------------------------- mapping

    private static bool IsLive(string state) =>
        state is not ("canceled" or "expired" or "failed_to_create" or "trial_ended");

    private static SubscriptionInfo ToInfo(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents,
        s.ProductPriceInCents is null ? null : s.ProductPriceInCents / 100m,
        s.State?.Value ?? "unknown",
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CanceledAt);

    private static string? DescribeErrorList(Exception ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        _ => null,
    };

    // ---------------------------------------------------------------- plumbing

    private async Task<T> WithUserLock<T>(string userName, CancellationToken ct, Func<Task<T>> body)
    {
        var gate = _locks[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(userName) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await body(); }
        finally { gate.Release(); }
    }

    /// <summary>One home for the total budget. Reads also stop when the caller disconnects; writes never do.</summary>
    private async Task<T> Bounded<T>(CancellationToken ct, bool write, Func<CancellationToken, Task<T>> work)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new SubscriptionException(SubscriptionFailure.Timeout, "Billing did not answer in time.");
        }
    }

    /// <summary>The single translation of SDK failures into <see cref="SubscriptionException"/>.</summary>
    private async Task<T> Call<T>(string op, Func<Task<T>> call, bool write = false, bool notFoundIsOk = false,
        Func<Exception, string?>? detail = null)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is ApiException or SdkException)
        {
            var status = (ex as ApiException)?.StatusCode;
            var correlation = (ex as ApiException)?.Headers is { } h && h.TryGetValues("X-Request-Id", out var ids) ? ids.FirstOrDefault() : null;
            var level = notFoundIsOk && status == HttpStatusCode.NotFound ? LogLevel.Debug : LogLevel.Warning;
            _logger.Log(level, ex, "Maxio {Operation} failed: status {Status} request-id {RequestId}", op, (int?)status, correlation);

            if (ex is ResponseDeserializationException rde)
                throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing returned a response that could not be processed.", write && rde.StatusCode is >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices, ex);
            if (ex is SdkTimeoutException)
                throw new SubscriptionException(SubscriptionFailure.Timeout, "Billing did not answer in time.", write, ex);
            if (ex is SdkConnectionException)
                throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing is unreachable.", write, ex);
            if (ex is AuthSchemeException)
                throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing is unavailable.", false, ex);

            return status switch
            {
                HttpStatusCode.NotFound => throw new SubscriptionException(SubscriptionFailure.NotFound, "Not found.", false, ex),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing is unavailable.", false, ex),
                HttpStatusCode.TooManyRequests => throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is temporarily unavailable.", false, ex),
                // A 4xx on a write may mean "already exists / done": settle by read; the error stands if the read finds nothing.
                HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity =>
                    throw new SubscriptionException(SubscriptionFailure.Rejected, detail?.Invoke(ex) ?? "Billing rejected the request.", write, ex),
                _ when status is >= HttpStatusCode.InternalServerError =>
                    throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing failed.", write, ex),
                _ => throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing failed.", false, ex),
            };
        }
    }
}
