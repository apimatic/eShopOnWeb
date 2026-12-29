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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using M = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription capability on top of Maxio Advanced Billing. The eShop user is the Maxio customer whose
/// <c>reference</c> equals the user name, so no local storage is needed.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    // Every write is sent exactly once: the SDK must never resend it.
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioGate _gate;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioGate gate, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _gate = gate;
        _settings = settings.Value;
        _users = users;
        _logger = logger;
    }

    /// <summary>
    /// Time budget of one service operation. Reads also stop when the caller goes away; writes run on the
    /// budget alone so a hang-up never cuts one after Maxio may have acted.
    /// </summary>
    private sealed class Op : IDisposable
    {
        private readonly CancellationTokenSource _read;
        private readonly CancellationTokenSource _write;
        public CancellationToken Caller { get; }
        public CancellationToken Read => _read.Token;
        public CancellationToken Write => _write.Token;

        public Op(CancellationToken caller)
        {
            Caller = caller;
            _read = CancellationTokenSource.CreateLinkedTokenSource(caller);
            _read.CancelAfter(Budget);
            _write = new CancellationTokenSource(Budget);
        }

        public void Dispose()
        {
            _read.Dispose();
            _write.Dispose();
        }
    }

    // ---------------------------------------------------------------- public surface

    public async Task<PlanListResult> ListPlansAsync(CancellationToken ct)
    {
        using var op = new Op(ct);
        var (plans, truncated) = await WalkPlansAsync(op);
        return new PlanListResult { Items = plans.Select(MapPlan).ToList(), Truncated = truncated };
    }

    public async Task<SubscriptionListResult> ListMineAsync(string userName, CancellationToken ct)
    {
        using var op = new Op(ct);
        var customerId = await FindCustomerIdAsync(op, userName);
        if (customerId is null)
        {
            return new SubscriptionListResult();
        }
        var (subs, truncated) = await WalkSubscriptionsAsync(op, customerId.Value);
        return new SubscriptionListResult { Items = subs.Select(MapSubscription).ToList(), Truncated = truncated };
    }

    public async Task<SubscriptionActionResult> SubscribeAsync(string userName, string planHandle, CancellationToken ct)
    {
        using var op = new Op(ct);
        await RequireOfferedPlanAsync(op, planHandle);

        return await _gate.TakeTurnAsync(userName, async () =>
        {
            var customerId = await EnsureCustomerAsync(op, userName);

            var existing = await FindLiveAsync(op, customerId, planHandle);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe: caller already holds subscription {SubscriptionId} to the requested plan", existing.Id);
                return new SubscriptionActionResult { Subscription = MapSubscription(existing), AlreadyApplied = true };
            }

            try
            {
                var created = await CallAsync(op, "CreateSubscription", write: true,
                    t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new M.CreateSubscriptionRequest
                        {
                            Subscription = new M.CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // Plans take no card: bill by invoice instead of charging a stored payment method.
                                PaymentCollectionMethod = CollectionMethod.Remittance
                            }
                        }
                    }, WriteOnce, t),
                    ErrorListDetail);
                var sub = created.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable response.", true);
                _logger.LogInformation("Subscribe: created subscription {SubscriptionId}", sub.Id);
                return new SubscriptionActionResult { Subscription = MapSubscription(sub) };
            }
            catch (SubscriptionException failure) when (failure.OutcomeUnknown || failure.StatusCode == 422)
            {
                var found = await ReconcileAsync(() => FindLiveAsync(op, customerId, planHandle), failure);
                _logger.LogWarning("Subscribe: write outcome unclear ({Status}); re-read found subscription {SubscriptionId}", failure.StatusCode, found.Id);
                return new SubscriptionActionResult { Subscription = MapSubscription(found), AlreadyApplied = true };
            }
        }, op.Read);
    }

    public async Task<SubscriptionActionResult> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct)
    {
        using var op = new Op(ct);
        var customerId = await FindCustomerIdAsync(op, userName) ?? throw NotFound();

        return await _gate.TakeTurnAsync($"sub:{subscriptionId}", async () =>
        {
            var current = await RequireOwnedAsync(op, customerId, subscriptionId);
            await RequireOfferedPlanAsync(op, planHandle);

            if (IsLive(current) && current.Product?.Handle == planHandle)
            {
                return new SubscriptionActionResult { Subscription = MapSubscription(current), AlreadyApplied = true };
            }
            if (!(current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing))
            {
                throw new SubscriptionException(409, "The subscription is not active and cannot be switched.");
            }

            try
            {
                var migrated = await CallAsync(op, "MigrateSubscriptionProduct", write: true,
                    t => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new M.SubscriptionProductMigrationRequest
                        {
                            Migration = new M.SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, WriteOnce, t),
                    ErrorListDetail);
                var sub = migrated.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable response.", true);
                _logger.LogInformation("Switch: subscription {SubscriptionId} migrated", subscriptionId);
                return new SubscriptionActionResult { Subscription = MapSubscription(sub) };
            }
            catch (SubscriptionException failure) when (failure.OutcomeUnknown)
            {
                var found = await ReconcileAsync(async () =>
                {
                    var now = await RequireOwnedAsync(op, customerId, subscriptionId);
                    return IsLive(now) && now.Product?.Handle == planHandle ? now : null;
                }, failure);
                return new SubscriptionActionResult { Subscription = MapSubscription(found), AlreadyApplied = true };
            }
        }, op.Read);
    }

    public async Task<SubscriptionActionResult> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        using var op = new Op(ct);
        var customerId = await FindCustomerIdAsync(op, userName) ?? throw NotFound();

        return await _gate.TakeTurnAsync($"sub:{subscriptionId}", async () =>
        {
            var current = await RequireOwnedAsync(op, customerId, subscriptionId);
            if (current.State == SubscriptionState.Canceled)
            {
                return new SubscriptionActionResult { Subscription = MapSubscription(current), AlreadyApplied = true };
            }

            try
            {
                var canceled = await CallAsync(op, "CancelSubscription", write: true,
                    t => _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, WriteOnce, t));
                var sub = canceled.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable response.", true);
                _logger.LogInformation("Cancel: subscription {SubscriptionId} canceled", subscriptionId);
                return new SubscriptionActionResult { Subscription = MapSubscription(sub) };
            }
            catch (SubscriptionException failure) when (failure.OutcomeUnknown || failure.StatusCode == 422)
            {
                var found = await ReconcileAsync(async () =>
                {
                    var now = await RequireOwnedAsync(op, customerId, subscriptionId);
                    return now.State == SubscriptionState.Canceled ? now : null;
                }, failure);
                return new SubscriptionActionResult { Subscription = MapSubscription(found), AlreadyApplied = true };
            }
        }, op.Read);
    }

    // ---------------------------------------------------------------- customer

    private async Task<int?> FindCustomerIdAsync(Op op, string userName)
    {
        return await CallAsync(op, "ReadCustomerByReference", write: false, async t =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: t);
                return response.Customer.Id;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return (int?)null;
            }
        });
    }

    private async Task<int> EnsureCustomerAsync(Op op, string userName)
    {
        var id = await FindCustomerIdAsync(op, userName);
        if (id is not null)
        {
            return id.Value;
        }

        var user = await _users.FindByNameAsync(userName) ?? throw NotFound();
        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new SubscriptionException(422, "The account has no e-mail address, which billing requires.");
        }
        var local = email.Split('@')[0];

        try
        {
            var created = await CallAsync(op, "CreateCustomer", write: true,
                t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new M.CreateCustomerRequest
                    {
                        Customer = new M.CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = userName
                        }
                    }
                }, WriteOnce, t));
            return created.Customer.Id ?? throw new SubscriptionException(502, "Billing provider returned an unreadable response.", true);
        }
        catch (SubscriptionException failure) when (failure.OutcomeUnknown || failure.StatusCode == 422)
        {
            var found = await ReconcileAsync(async () =>
                await FindCustomerIdAsync(op, userName) is int existing
                    ? new System.Runtime.CompilerServices.StrongBox<int>(existing)
                    : null, failure);
            return found.Value;
        }
    }

    // ---------------------------------------------------------------- reads

    private async Task<(List<M.Product> Plans, bool Truncated)> WalkPlansAsync(Op op)
    {
        var handle = "handle:" + _settings.ProductFamilyHandle;
        var (items, truncated) = await WalkAsync(op, "ListProductsForProductFamily", async (page, t) =>
            await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = handle, Page = page, PerPage = PerPage }, cancellationToken: t));
        var plans = items.Select(i => i.Product).Where(p => p?.Handle is not null && p.ArchivedAt is null).Select(p => p!).ToList();
        return (plans, truncated);
    }

    private async Task RequireOfferedPlanAsync(Op op, string planHandle)
    {
        var (plans, truncated) = await WalkPlansAsync(op);
        if (plans.Any(p => p.Handle == planHandle))
        {
            return;
        }
        if (truncated)
        {
            throw new SubscriptionException(502, "The plan list is too large to verify the requested plan.");
        }
        throw new SubscriptionException(400, "The requested plan is not offered.");
    }

    private async Task<(List<M.Subscription> Subs, bool Truncated)> WalkSubscriptionsAsync(Op op, int customerId)
    {
        var (items, truncated) = await WalkAsync(op, "ListSubscriptions", async (page, t) =>
            await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PerPage }, cancellationToken: t));
        var subs = items
            .Select(i => i.Subscription)
            .Where(s => s is { Id: not null, Product: not null }
                        && s.Product.ProductFamily?.Handle == _settings.ProductFamilyHandle
                        && (s.Customer?.Id is null || s.Customer.Id == customerId))
            .Select(s => s!)
            .ToList();
        return (subs, truncated);
    }

    private async Task<M.Subscription?> FindLiveAsync(Op op, int customerId, string planHandle)
    {
        var (subs, truncated) = await WalkSubscriptionsAsync(op, customerId);
        var match = subs.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle);
        if (match is null && truncated)
        {
            throw new SubscriptionException(502, "The subscription list is too large to verify.");
        }
        return match;
    }

    private async Task<M.Subscription> RequireOwnedAsync(Op op, int customerId, int subscriptionId)
    {
        var (subs, truncated) = await WalkSubscriptionsAsync(op, customerId);
        var match = subs.FirstOrDefault(s => s.Id == subscriptionId);
        if (match is not null)
        {
            return match;
        }
        throw truncated
            ? new SubscriptionException(502, "The subscription list is too large to verify.")
            : NotFound();
    }

    /// <summary>Walks a page-numbered list. A failed page fails the whole read; only the own page cap reports "truncated".</summary>
    private async Task<(List<T> Items, bool Truncated)> WalkAsync<T>(Op op, string name,
        Func<int, CancellationToken, Task<IReadOnlyList<T>>> fetch)
    {
        var all = new List<T>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var current = page;
            var batch = await CallAsync(op, name, write: false, t => fetch(current, t));
            all.AddRange(batch);
            if (batch.Count < PerPage)
            {
                return (all, false);
            }
        }
        return (all, true);
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>
    /// The only place SDK exceptions are caught: converts them to <see cref="SubscriptionException"/>.
    /// Writes use the budget-only token; reads also stop when the caller disconnects.
    /// </summary>
    private async Task<T> CallAsync<T>(Op op, string name, bool write, Func<CancellationToken, Task<T>> call,
        Func<ApiException, string?>? detail = null)
    {
        var token = write ? op.Write : op.Read;
        try
        {
            await _gate.Calls.WaitAsync(token);
            try
            {
                return await call(token);
            }
            finally
            {
                _gate.Calls.Release();
            }
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var requestId = RequestId(ex);
            _logger.LogError("Maxio {Operation} failed with HTTP {Status} ({Kind}) requestId={RequestId}",
                name, status, ex.GetType().Name, requestId);
            // A 2xx we cannot read: the write may have taken effect.
            if (ex is ResponseDeserializationException && status is >= 200 and < 300)
            {
                throw new SubscriptionException(502, "Billing provider returned an unreadable response.", write, ex);
            }
            throw status switch
            {
                422 => new SubscriptionException(422, detail?.Invoke(ex) ?? "Billing provider rejected the request.", false, ex),
                429 => new SubscriptionException(503, "Billing is temporarily unavailable.", false, ex),
                _ => new SubscriptionException(502, "Billing provider error.", false, ex),
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("Maxio {Operation} timed out", name);
            throw new SubscriptionException(504, "Billing provider did not answer in time.", write, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError("Maxio {Operation} connection failure", name);
            throw new SubscriptionException(502, "Billing provider is unreachable.", write, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not usable for {Operation}", name);
            throw new SubscriptionException(502, "Billing provider error.", false, ex);
        }
        catch (OperationCanceledException ex) when (!op.Caller.IsCancellationRequested)
        {
            _logger.LogError("Maxio {Operation} exceeded the call budget", name);
            throw new SubscriptionException(504, "Billing provider did not answer in time.", write, ex);
        }
    }

    /// <summary>
    /// After a write whose outcome is unknown (or a refusal that may mean "already there"), read once more:
    /// a match is the success; otherwise the original failure stands.
    /// </summary>
    private static async Task<T> ReconcileAsync<T>(Func<Task<T?>> read, SubscriptionException failure) where T : class
    {
        T? found = null;
        try { found = await read(); }
        catch (SubscriptionException) { /* keep the original failure */ }
        return found ?? throw (failure.OutcomeUnknown
            ? new SubscriptionException(failure.StatusCode, "The outcome of the billing request is unknown; check your subscriptions before retrying.", true, failure)
            : failure);
    }

    private static string? RequestId(ApiException ex)
    {
        try
        {
            foreach (var name in new[] { "X-Request-Id", "Request-Id" })
            {
                if (ex.Headers.TryGetValues(name, out var values))
                {
                    return values.FirstOrDefault();
                }
            }
        }
        catch (Exception) { /* diagnostics only */ }
        return null;
    }

    private static string? ErrorListDetail(ApiException ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m) => m.Errors.FirstOrDefault(),
        ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m) => m.Errors.FirstOrDefault(),
        _ => null,
    };

    private static SubscriptionException NotFound() => new(404, "Not found.");

    private static bool IsLive(M.Subscription s) =>
        !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired
          || s.State == SubscriptionState.FailedToCreate || s.State == SubscriptionState.TrialEnded);

    // ---------------------------------------------------------------- mapping

    private static SubscriptionPlanDto MapPlan(M.Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto MapSubscription(M.Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        State = s.State?.Value,
        NextBillingAt = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
    };
}
