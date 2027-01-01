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

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing (system of record).
/// Writes go out once (no SDK retries); an uncertain outcome is settled by reading the record by the caller's key.
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 25;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(30) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> users,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanListResult> ListPlansAsync(CancellationToken ct)
    {
        using var scope = new CallScope(ct);
        try
        {
            var (products, truncated) = await WalkPlansAsync(scope.Read);
            return new PlanListResult { Plans = products.Select(ToPlan).ToList(), Truncated = truncated };
        }
        catch (Exception ex) when (ex is not SubscriptionException and not OperationCanceledException)
        {
            throw Translate(ex, "list plans");
        }
    }

    private async Task<(List<Product> Plans, bool Truncated)> WalkPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var response = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                },
                cancellationToken: ct);

            foreach (var item in response)
            {
                if (item.Product is { ArchivedAt: null, Handle: not null } product)
                    plans.Add(product);
            }

            if (response.Count < PlanPageSize)
                return (plans, false);
        }

        return (plans, true);
    }

    /// <summary>The plan handle must be one the configured family offers.</summary>
    private async Task<Product> RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        var (plans, truncated) = await WalkPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan != null)
            return plan;
        if (truncated)
            throw new SubscriptionException(503, "The plan catalog could not be read completely. Try again later.");
        throw new SubscriptionException(422, $"Plan '{planHandle}' is not offered.");
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, string? idempotencyKey, CancellationToken ct)
    {
        using var scope = new CallScope(ct);
        try
        {
            await RequireOfferedPlanAsync(planHandle, scope.Read);
            var user = await ResolveUserAsync(userName);
            var customerId = await EnsureCustomerAsync(user, scope.Read, scope.Write);

            string key;
            if (idempotencyKey != null)
            {
                key = idempotencyKey;
                var existing = await FindByReferenceAsync(key, scope.Read);
                if (existing != null)
                {
                    // Same key = same request: the first success is the answer for everyone under it.
                    if (existing.Customer?.Id != customerId || !HasPlan(existing, planHandle) || !IsLive(existing))
                        throw new SubscriptionException(409, "This Idempotency-Key was already used for a different or failed request; use a new key.");
                    return ToDto(existing);
                }
            }
            else
            {
                // No key: what the user holds now decides. A live subscription on exactly this plan is the answer.
                var mine = await ListCustomerSubscriptionsAsync(customerId, scope.Read);
                var live = mine.FirstOrDefault(s => IsLive(s) && HasPlan(s, planHandle));
                if (live != null)
                    return ToDto(live);
                key = Guid.NewGuid().ToString("N");
            }

            var body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = planHandle,
                    CustomerId = customerId,
                    Reference = key,
                    // Plans need no card on file: bill by invoice (remittance) rather than automatic card collection.
                    PaymentCollectionMethod = CollectionMethod.Remittance,
                },
            };
            body.AdditionalProperties.Set("uniqueness_token", key);

            var created = await WriteOnceAsync("create subscription", key,
                async () => RequireSubscription((await _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest { Body = body },
                    SendOnce, scope.Write)).Subscription),
                async () =>
                {
                    var found = await FindByReferenceAsync(key, scope.Write);
                    return found?.Customer?.Id == customerId && HasPlan(found, planHandle) && IsLive(found) ? found : null;
                }, scope.Write);

            _logger.LogInformation("Subscribed user {UserId} to {Plan}: subscription {SubscriptionId} key {Key}",
                user.Id, planHandle, created.Id, key);
            return ToDto(await ConfirmAsync(created, scope.Write));
        }
        catch (Exception ex) when (ex is not SubscriptionException and not OperationCanceledException)
        {
            throw Translate(ex, "subscribe");
        }
    }

    // --------------------------------------------------------------- read

    public async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct)
    {
        using var scope = new CallScope(ct);
        try
        {
            var user = await ResolveUserAsync(userName);
            var customerId = await FindCustomerIdAsync(user.Id, scope.Read);
            if (customerId == null)
                return Array.Empty<SubscriptionDto>();
            var subs = await ListCustomerSubscriptionsAsync(customerId.Value, scope.Read);
            return subs.Select(ToDto).ToList();
        }
        catch (Exception ex) when (ex is not SubscriptionException and not OperationCanceledException)
        {
            throw Translate(ex, "list subscriptions");
        }
    }

    // --------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, string? idempotencyKey, CancellationToken ct)
    {
        using var scope = new CallScope(ct);
        try
        {
            await RequireOfferedPlanAsync(planHandle, scope.Read);
            var current = await LoadOwnedAsync(userName, subscriptionId, scope.Read);

            if (IsLive(current) && HasPlan(current, planHandle))
                return ToDto(current); // already where the caller wants it

            if (!IsLive(current))
                throw new SubscriptionException(409, "The subscription is no longer active and cannot be switched.");

            var key = idempotencyKey ?? Guid.NewGuid().ToString("N");
            var body = new SubscriptionProductMigrationRequest
            {
                Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
            };
            body.AdditionalProperties.Set("uniqueness_token", key);

            var switched = await WriteOnceAsync("switch plan", key,
                async () => RequireSubscription((await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = body,
                    },
                    SendOnce, scope.Write)).Subscription),
                async () =>
                {
                    var now = await ReadSubscriptionAsync(subscriptionId, scope.Write);
                    return now != null && IsLive(now) && HasPlan(now, planHandle) ? now : null;
                }, scope.Write);

            _logger.LogInformation("Switched subscription {SubscriptionId} to {Plan} key {Key}", subscriptionId, planHandle, key);
            return ToDto(switched);
        }
        catch (Exception ex) when (ex is not SubscriptionException and not OperationCanceledException)
        {
            throw Translate(ex, "switch plan");
        }
    }

    // --------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, string? idempotencyKey, CancellationToken ct)
    {
        using var scope = new CallScope(ct);
        try
        {
            var current = await LoadOwnedAsync(userName, subscriptionId, scope.Read);
            if (current.State == SubscriptionState.Canceled)
                return ToDto(current); // cancel is terminal: success for every caller

            var key = idempotencyKey ?? Guid.NewGuid().ToString("N");
            var body = new CancellationRequest { Subscription = new CancellationOptions() };
            body.AdditionalProperties.Set("uniqueness_token", key);

            var canceled = await WriteOnceAsync("cancel subscription", key,
                async () => RequireSubscription((await _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = body,
                    },
                    SendOnce, scope.Write)).Subscription),
                async () =>
                {
                    var now = await ReadSubscriptionAsync(subscriptionId, scope.Write);
                    return now?.State == SubscriptionState.Canceled ? now : null;
                }, scope.Write);

            _logger.LogInformation("Canceled subscription {SubscriptionId} key {Key}", subscriptionId, key);
            return ToDto(canceled);
        }
        catch (Exception ex) when (ex is not SubscriptionException and not OperationCanceledException)
        {
            throw Translate(ex, "cancel subscription");
        }
    }

    // ------------------------------------------------------------- helpers

    /// <summary>
    /// Sends a write once. On a dropped call, a timeout or a 4xx, the record is looked up by the caller's key:
    /// found means the write (this one or an earlier one under the key) landed and is the success.
    /// </summary>
    private async Task<Subscription> WriteOnceAsync(string what, string key,
        Func<Task<Subscription>> write, Func<Task<Subscription?>> findByKey, CancellationToken settleToken)
    {
        try
        {
            return await write();
        }
        catch (Exception ex) when (ex is SdkConnectionException
                                   || (ex is ApiException api && ((int)api.StatusCode is >= 400 and < 500 || (int)api.StatusCode is >= 200 and < 300)))
        {
            _logger.LogWarning("{What} with key {Key} ended uncertain/refused ({Type}: {Detail}); looking it up by key",
                what, key, ex.GetType().Name, ex is ApiException a ? Describe(a) : ex.Message);
            // A 409 means the same key is being processed right now by another request: wait for it to land.
            var attempts = ex is ApiException { StatusCode: HttpStatusCode.Conflict } ? 8 : 1;
            Subscription? found = null;
            for (var i = 0; i < attempts && found == null; i++)
            {
                if (i > 0)
                    await Task.Delay(TimeSpan.FromSeconds(1), settleToken);
                try { found = await findByKey(); }
                catch (Exception lookup) when (lookup is not OperationCanceledException)
                {
                    _logger.LogWarning(lookup, "Could not settle {What} by key {Key}", what, key);
                }
            }

            if (found != null)
            {
                _logger.LogWarning("Settled {What} by reading key {Key}: the write had landed ({Reason})", what, key, ex.GetType().Name);
                return found;
            }
            throw;
        }
    }

    /// <summary>Signup can still be settling (pending) when the create returns: confirm the state with one read, best effort.</summary>
    private async Task<Subscription> ConfirmAsync(Subscription created, CancellationToken ct)
    {
        if (created.Id is not { } id || created.State != SubscriptionState.Pending)
            return created;
        try { return await ReadSubscriptionAsync(id, ct) ?? created; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return created; }
    }

    private static Subscription RequireSubscription(Subscription? subscription) =>
        subscription ?? throw new SubscriptionException(502, "The billing provider returned an incomplete response.");

    private async Task<ApplicationUser> ResolveUserAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        if (user == null)
            throw new SubscriptionException(401, "Unknown user.");
        return user;
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>find -> create -> on refusal find again. The customer stands for the user (reference = user id).</summary>
    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken read, CancellationToken write)
    {
        var id = await FindCustomerIdAsync(user.Id, read);
        if (id != null)
            return id.Value;

        var email = user.Email ?? user.UserName ?? throw new SubscriptionException(422, "The user has no email address.");
        var local = email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(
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
                },
                SendOnce, write);
            return created.Customer.Id ?? throw new SubscriptionException(502, "The billing provider returned an incomplete response.");
        }
        catch (Exception ex) when (ex is SdkConnectionException || (ex is ApiException api && (int)api.StatusCode is >= 400 and < 500))
        {
            var again = await FindCustomerIdAsync(user.Id, write);
            if (again != null)
                return again.Value;
            throw;
        }
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<List<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var response = await _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return response.Select(r => r.Subscription).OfType<Subscription>().ToList();
    }

    /// <summary>Ownership check before any write. Missing, foreign and unreadable all look like 404.</summary>
    private async Task<Subscription> LoadOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var user = await ResolveUserAsync(userName);
        var customerId = await FindCustomerIdAsync(user.Id, ct);
        var subscription = customerId == null ? null : await ReadSubscriptionAsync(subscriptionId, ct);
        if (subscription?.Customer?.Id is not { } owner || owner != customerId)
            throw new SubscriptionException(404, "Subscription not found.");
        return subscription;
    }

    private static bool IsLive(Subscription s) =>
        s.State is { } st
        && st != SubscriptionState.Canceled
        && st != SubscriptionState.Expired
        && st != SubscriptionState.FailedToCreate
        && st != SubscriptionState.TrialEnded;

    private static bool HasPlan(Subscription s, string handle) =>
        string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle ?? "",
        Name = p.Name ?? "",
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value ?? "",
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.Product?.PriceInCents ?? s.ProductPriceInCents ?? 0,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        NextBillingAt = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
        Reference = s.Reference,
    };

    /// <summary>One ladder: provider failure -> the status the caller sees. No provider text leaks out.</summary>
    private SubscriptionException Translate(Exception ex, string what)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Maxio {What}: unreadable response (status {Status})", what, (int)rde.StatusCode);
                return new SubscriptionException(502, "The billing provider returned a response that could not be processed.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                _logger.LogWarning("Maxio {What} failed: HTTP {Status}: {Detail}", what, status, Describe(api));
                return status switch
                {
                    401 or 403 => new SubscriptionException(502, "The billing provider is unavailable.", ex),
                    429 => new SubscriptionException(503, "The billing provider is busy. Try again later.", ex),
                    404 => new SubscriptionException(404, "Not found.", ex),
                    409 => new SubscriptionException(409, "Conflict with the current state of the subscription.", ex),
                    >= 400 and < 500 => new SubscriptionException(422, "The billing provider rejected the request.", ex),
                    _ => new SubscriptionException(502, "The billing provider failed.", ex),
                };
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio {What}: timed out", what);
                return new SubscriptionException(504, "The billing provider did not answer in time.", ex);
            case SdkConnectionException:
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {What}: provider unreachable or credentials unusable", what);
                return new SubscriptionException(502, "The billing provider is unavailable.", ex);
            default:
                _logger.LogError(ex, "Maxio {What}: unexpected error", what);
                return new SubscriptionException(500, "Unexpected error.", ex);
        }
    }

    private static string Describe(ApiException ex)
    {
        static string Trim(string s) => s.Length > 500 ? s[..500] : s;
        return ex switch
        {
            ApiException<RawError> raw => Trim(raw.Error.ReadAsString()),
            ApiException<CreateSubscriptionError> e => DescribeList(e.Error.TryGetErrorListResponseModel(out var m) ? m : null, e.Error),
            ApiException<MigrateSubscriptionProductError> e => DescribeList(e.Error.TryGetErrorListResponseModel(out var m) ? m : null, e.Error),
            ApiException<CreateCustomerError> e => e.Error.TryGetRawError(out var r) ? Trim(r.ReadAsString()) : "customer error body",
            _ => ex.Message,
        };

        static string DescribeList(ErrorListResponseModel? model, ApiError error) =>
            model != null ? Trim(string.Join("; ", model.Errors))
            : error.TryGetRawError(out var r) ? Trim(r.ReadAsString()) : "error body";
    }

    /// <summary>
    /// Whole-call budget. Reads also stop when the caller hangs up; writes run on the budget alone so a hang-up
    /// never cuts a write the provider is already carrying out.
    /// </summary>
    private sealed class CallScope : IDisposable
    {
        private readonly CancellationTokenSource _deadline = new(CallBudget);
        private readonly CancellationTokenSource _read;

        public CallScope(CancellationToken requestAborted)
        {
            _read = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, _deadline.Token);
        }

        public CancellationToken Read => _read.Token;
        public CancellationToken Write => _deadline.Token;

        public void Dispose()
        {
            _read.Dispose();
            _deadline.Dispose();
        }
    }
}
