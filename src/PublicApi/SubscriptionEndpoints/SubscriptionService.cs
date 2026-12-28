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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionService
{
    Task<ListPlansResponse> ListPlansAsync(CancellationToken ct);
    Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// Maxio is the system of record. The eShopOnWeb user maps to a Maxio customer through the customer
/// reference (= ApplicationUser.Id); no local persistence is involved.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPlanPages = 20;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _users;
    private readonly KeyedLock _locks;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> users, KeyedLock locks, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _users = users;
        _locks = locks;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var (plans, truncated) = await Guard(() => LoadPlans(cts.Token));
        return new ListPlansResponse(plans.Select(p => p.Dto).ToList(), truncated);
    }

    private sealed record Plan(string Handle, PlanDto Dto);

    private async Task<(List<Plan> Plans, bool Truncated)> LoadPlans(CancellationToken ct)
    {
        var plans = new List<Plan>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogError("Maxio product family '{Family}' was not found", _settings.ProductFamilyHandle);
                throw new SubscriptionException(502, "The subscription catalog is not available.", inner: ex);
            }

            foreach (var item in items)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null) continue;
                plans.Add(new Plan(p.Handle, new PlanDto(p.Handle, p.Name ?? p.Handle, p.PriceInCents ?? 0,
                    p.Interval, p.IntervalUnit?.Value)));
            }
            if (items.Count < PerPage) return (plans, false);
        }
        _logger.LogWarning("Plan list reached the {Max}-page ceiling", MaxPlanPages);
        return (plans, true);
    }

    private async Task<Plan> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "planHandle is required.");
        var (plans, truncated) = await LoadPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated) throw new SubscriptionException(503, "The plan catalog could not be read completely; try again later.");
        throw new SubscriptionException(400, $"'{handle}' is not an available plan.");
    }

    // ---------------------------------------------------------------- reads

    public async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        return await Guard(async () =>
        {
            var user = await RequireUser(userName);
            var customerId = await FindCustomerId(user.Id, cts.Token);
            if (customerId is null) return Array.Empty<SubscriptionDto>();
            var subs = await OwnSubscriptions(customerId.Value, cts.Token);
            return (IReadOnlyList<SubscriptionDto>)subs.Select(ToDto).ToList();
        });
    }

    private async Task<List<Subscription>> OwnSubscriptions(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return list.Select(r => r.Subscription)
            .Where(s => s?.Id is not null && InFamily(s))
            .Select(s => s!)
            .ToList();
    }

    private bool InFamily(Subscription? s) =>
        string.Equals(s?.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase);

    private async Task<int?> FindCustomerId(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        return await Guard(async () =>
        {
            var user = await RequireUser(userName);
            var plan = await RequireOfferedPlan(planHandle, cts.Token);
            if (string.IsNullOrWhiteSpace(user.Email))
                throw new SubscriptionException(422, "The account has no email address, which billing requires.");

            using var gate = await _locks.AcquireAsync(user.Id, cts.Token);

            var customerId = await EnsureCustomer(user, cts.Token);

            // REPEATS: already holds a live subscription to this plan -> that is the answer.
            var existing = await FindLive(customerId, plan.Handle, cts.Token);
            if (existing is not null) return (ToDto(existing), false);

            // The write runs on its own budget so a client hang-up never cuts it short.
            ProviderFailure failure;
            using (var wcts = new CancellationTokenSource(Budget))
            {
                try
                {
                    var resp = await _client.Subscriptions.CreateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    // Plans take no card: bill by invoice (remittance) instead of automatic card collection.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        }, cancellationToken: wcts.Token);
                    var created = resp.Subscription;
                    if (created?.Id is null || !IsLive(created.State))
                        throw new SubscriptionException(422, "The subscription could not be activated.");
                    _logger.LogInformation("Subscribed user {UserId} to {Plan}: subscription {SubscriptionId}", user.Id, plan.Handle, created.Id);
                    return (ToDto(created), true);
                }
                catch (ApiException<CreateSubscriptionError> ex)
                {
                    var msgs = ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : Array.Empty<string>();
                    failure = new ProviderFailure(ex.StatusCode, msgs, ex);
                }
                catch (Exception ex) when (IsSdk(ex))
                {
                    failure = ProviderFailure.From(ex);
                }
            }

            // Refused or dropped: the user may still hold what they asked for.
            using var scts = new CancellationTokenSource(SettleBudget);
            var settled = await TrySettle(() => FindLive(customerId, plan.Handle, scts.Token));
            if (settled is not null) return (ToDto(settled), false);
            throw failure.ToException(_logger, "subscribe");
        });
    }

    private async Task<int> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var id = await FindCustomerId(user.Id, ct);
        if (id is not null) return id.Value;

        ProviderFailure failure;
        using (var wcts = new CancellationTokenSource(Budget))
        {
            try
            {
                var email = user.Email!;
                var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
                var resp = await _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                                LastName = "eShopOnWeb",
                                Email = email,
                                Reference = user.Id,
                            },
                        },
                    }, cancellationToken: wcts.Token);
                if (resp.Customer.Id is int created) return created;
                failure = new ProviderFailure(HttpStatusCode.OK, new[] { "Customer was created without an id." }, null);
            }
            catch (ApiException<CreateCustomerError> ex)
            {
                var msgs = ex.Error.TryGetCustomerErrorResponseModel(out var m)
                    ? new[] { m.Errors?.ToString() ?? "Customer was rejected." }
                    : Array.Empty<string>();
                failure = new ProviderFailure(ex.StatusCode, msgs, ex);
            }
            catch (Exception ex) when (IsSdk(ex))
            {
                failure = ProviderFailure.From(ex);
            }
        }

        // A parallel creation (another instance) or a dropped call: the customer may exist now.
        using var scts = new CancellationTokenSource(SettleBudget);
        var settled = await TrySettle(() => FindCustomerId(user.Id, scts.Token));
        if (settled is not null) return settled.Value;
        throw failure.ToException(_logger, "create customer");
    }

    private async Task<Subscription?> FindLive(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await OwnSubscriptions(customerId, ct);
        return subs.FirstOrDefault(s => s.Product?.Handle == planHandle && IsLive(s.State));
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        return await Guard(async () =>
        {
            var user = await RequireUser(userName);
            var plan = await RequireOfferedPlan(planHandle, cts.Token);

            using var gate = await _locks.AcquireAsync(user.Id, cts.Token);
            var current = await RequireOwned(user, subscriptionId, cts.Token);

            if (!IsLive(current.State))
                throw new SubscriptionException(422, "The subscription is not active and cannot be switched.");
            if (current.Product?.Handle == plan.Handle) return ToDto(current);

            ProviderFailure failure;
            using (var wcts = new CancellationTokenSource(Budget))
            {
                try
                {
                    var resp = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration
                                {
                                    ProductHandle = plan.Handle,
                                    PreservePeriod = true,
                                },
                            },
                        }, cancellationToken: wcts.Token);
                    if (resp.Subscription is { Id: not null } migrated)
                    {
                        _logger.LogInformation("Switched subscription {SubscriptionId} of user {UserId} to {Plan}", subscriptionId, user.Id, plan.Handle);
                        return ToDto(migrated);
                    }
                    throw new SubscriptionException(502, "Billing returned an unreadable result.");
                }
                catch (ApiException<MigrateSubscriptionProductError> ex)
                {
                    var msgs = ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : Array.Empty<string>();
                    failure = new ProviderFailure(ex.StatusCode, msgs, ex);
                }
                catch (Exception ex) when (IsSdk(ex))
                {
                    failure = ProviderFailure.From(ex);
                }
            }

            using var scts = new CancellationTokenSource(SettleBudget);
            var settled = await TrySettle(async () =>
            {
                var r = await ReadSub(subscriptionId, scts.Token);
                return r.Product?.Handle == plan.Handle ? r : null;
            });
            if (settled is not null) return ToDto(settled);
            throw failure.ToException(_logger, "switch");
        });
    }

    // ---------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        return await Guard(async () =>
        {
            var user = await RequireUser(userName);
            using var gate = await _locks.AcquireAsync(user.Id, cts.Token);
            var current = await RequireOwned(user, subscriptionId, cts.Token);

            if (current.State == SubscriptionState.Canceled) return ToDto(current);

            ProviderFailure failure;
            using (var wcts = new CancellationTokenSource(Budget))
            {
                try
                {
                    // No body: cancels immediately. SDK retries are off for this DELETE; the settle read owns recovery.
                    var resp = await _client.SubscriptionStatus.CancelSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                        new RequestOptions { MaxRetries = 0 },
                        wcts.Token);
                    if (resp.Subscription is { Id: not null } canceled)
                    {
                        _logger.LogInformation("Canceled subscription {SubscriptionId} of user {UserId}", subscriptionId, user.Id);
                        return ToDto(canceled);
                    }
                    throw new SubscriptionException(502, "Billing returned an unreadable result.");
                }
                catch (ApiException<CancelSubscriptionError> ex)
                {
                    var msgs = new List<string>();
                    if (ex.Error.TryGetCancelSubscriptionErrorResponse(out var u))
                    {
                        if (u.TryGetErrorListResponseModel(out var list)) msgs.AddRange(list.Errors);
                        else if (u.TryGetSingleErrorResponseModel(out var single)) msgs.Add(single.Error);
                    }
                    failure = new ProviderFailure(ex.StatusCode, msgs, ex);
                }
                catch (Exception ex) when (IsSdk(ex))
                {
                    failure = ProviderFailure.From(ex);
                }
            }

            using var scts = new CancellationTokenSource(SettleBudget);
            var settled = await TrySettle(async () =>
            {
                var r = await ReadSub(subscriptionId, scts.Token);
                return r.State == SubscriptionState.Canceled ? r : null;
            });
            if (settled is not null) return ToDto(settled);
            throw failure.ToException(_logger, "cancel");
        });
    }

    // ---------------------------------------------------------------- helpers

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
            cancellationToken: ct);
        return r.Subscription ?? throw new SubscriptionException(502, "Billing returned an unreadable result.");
    }

    /// <summary>The subscription must belong to the caller (and be in the offered family); otherwise 404 — never reveals other users' ids.</summary>
    private async Task<Subscription> RequireOwned(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerId(user.Id, ct);
        if (customerId is not null)
        {
            var own = (await OwnSubscriptions(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (own is not null) return own;
        }
        throw new SubscriptionException(404, "Subscription not found.");
    }

    private async Task<ApplicationUser> RequireUser(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    private static CancellationTokenSource Bounded(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static bool IsLive(SubscriptionState? state) =>
        state is not null &&
        state != SubscriptionState.Canceled &&
        state != SubscriptionState.Expired &&
        state != SubscriptionState.FailedToCreate &&
        state != SubscriptionState.TrialEnded;

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id!.Value,
        s.Product?.Handle ?? string.Empty,
        s.Product?.Name ?? string.Empty,
        s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        s.State?.Value ?? "unknown",
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CanceledAt);

    private static bool IsSdk(Exception ex) => ex is SdkException;

    /// <summary>Settle read: a failure of the read itself just means "not settled".</summary>
    private async Task<T?> TrySettle<T>(Func<Task<T?>> read)
    {
        try { return await read(); }
        catch (Exception ex) when (ex is SdkException or SubscriptionException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Settle read failed");
            return default;
        }
    }

    private Task<T> Guard<T>(Func<Task<T>> call) => GuardCore(call);

    /// <summary>The one translation boundary from SDK failures to caller-facing outcomes.</summary>
    private async Task<T> GuardCore<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionException) { throw; }
        catch (ApiException ex)   // includes ApiException<TError> and ResponseDeserializationException
        {
            throw ProviderFailure.From(ex).ToException(_logger, "billing call");
        }
        catch (SdkException ex)
        {
            throw ProviderFailure.From(ex).ToException(_logger, "billing call");
        }
    }

    private sealed class ProviderFailure
    {
        public HttpStatusCode? Status { get; }
        public IReadOnlyList<string> Messages { get; }
        public Exception? Inner { get; }
        public bool Timeout { get; init; }

        public ProviderFailure(HttpStatusCode? status, IReadOnlyList<string> messages, Exception? inner)
        {
            Status = status;
            Messages = messages;
            Inner = inner;
        }

        public static ProviderFailure From(Exception ex) => ex switch
        {
            SdkTimeoutException => new ProviderFailure(null, Array.Empty<string>(), ex) { Timeout = true },
            ApiException a => new ProviderFailure(a.StatusCode, Array.Empty<string>(), ex),
            _ => new ProviderFailure(null, Array.Empty<string>(), ex),
        };

        public SubscriptionException ToException(ILogger logger, string op)
        {
            var code = (int?)Status;
            if (code == 422)
            {
                logger.LogWarning("Maxio refused {Operation}: {Errors}", op, string.Join("; ", Messages));
                return new SubscriptionException(422, Messages.Count > 0 ? Messages[0] : "Billing refused the request.", Messages, Inner);
            }
            if (code == 404)
            {
                logger.LogWarning("Maxio answered 404 for {Operation}", op);
                return new SubscriptionException(404, "Subscription not found.", inner: Inner);
            }
            logger.LogError(Inner, "Maxio {Operation} failed (status {Status})", op, code);
            if (Timeout) return new SubscriptionException(504, "Billing did not answer in time.", inner: Inner);
            return new SubscriptionException(502, "Billing is temporarily unavailable.", inner: Inner);
        }
    }
}
