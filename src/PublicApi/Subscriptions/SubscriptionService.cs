using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SdkRequestOptions = MaxioAdvancedBilling.Core.RequestOptions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscription capability backed by Maxio Advanced Billing (system of record).
/// Every write is settled against live Maxio state: read before the write, and read again
/// after a refusal or a dropped call, so repeats yield one customer / one subscription.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private const int PerPage = 200;
    private const int MaxPlanPages = 10;

    // Maxio allows 4 concurrent calls per site.
    private static readonly SemaphoreSlim MaxioGate = new(4, 4);
    // Fixed-size striped lock: cuts same-instance double-clicks; holds no per-user state.
    private static readonly SemaphoreSlim[] Stripes = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly SdkRequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _logger = logger;
    }

    // ---- per-request budget: reads stop on client hang-up, writes only on the budget ----
    private sealed class Op : IDisposable
    {
        private readonly CancellationTokenSource _budget = new(Budget);
        private readonly CancellationTokenSource _read;
        public Op(CancellationToken requestAborted) => _read = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, _budget.Token);
        public CancellationToken Read => _read.Token;
        public CancellationToken Write => _budget.Token;
        public void Dispose() { _read.Dispose(); _budget.Dispose(); }
    }

    private sealed record Failure(int Status, string Message, Exception Cause, int? RetryAfter = null);

    // ================= public operations =================

    public async Task<ListSubscriptionPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        using var op = new Op(ct);
        var (plans, complete) = await GetPlansAsync(op);
        return new ListSubscriptionPlansResponse { Plans = plans.Select(ToPlanDto).ToList(), IsComplete = complete };
    }

    public async Task<ListSubscriptionsResponse> ListMySubscriptionsAsync(string username, CancellationToken ct)
    {
        using var op = new Op(ct);
        var user = await RequireUserAsync(username);
        var customerId = await FindCustomerIdAsync(user.Id, op.Read);
        if (customerId is null)
            return new ListSubscriptionsResponse();
        var subs = await GetSubscriptionsAsync(customerId.Value, op.Read);
        return new ListSubscriptionsResponse
        {
            Subscriptions = subs.Where(InConfiguredFamily).OrderBy(s => s.Id).Select(ToDto).ToList(),
            IsComplete = true // the map shows no cap on this list
        };
    }

    public async Task<SubscriptionDto> SubscribeAsync(string username, string? planHandle, CancellationToken ct)
    {
        using var op = new Op(ct);
        var user = await RequireUserAsync(username);
        var handle = await ValidatePlanAsync(planHandle, op);

        return await WithStripeAsync(user.Id, op, async () =>
        {
            var customerId = await EnsureCustomerAsync(user, op);

            var existing = await FindLiveAsync(customerId, handle, op.Read);
            if (existing is not null)
            {
                _logger.LogInformation("subscribe: already held, user {UserId} sub {SubId} plan {Plan}", user.Id, existing.Id, handle);
                return ToDto(existing);
            }

            Failure? failure = null;
            Subscription? created = null;
            try
            {
                var resp = await Limited(() => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new MaxioAdvancedBilling.Models.CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                // Shoppers are not asked for a card: invoice-style collection (no payment profile required).
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            }
                        }
                    }, NoRetry, op.Write), op.Write);
                created = resp.Subscription;
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                failure = Classify(ex, ex.Error.Match(
                    onErrorListResponseModel: e => string.Join("; ", e.Errors),
                    otherwise: raw => Truncate(raw.ReadAsString())));
            }
            catch (ApiException ex) { failure = Classify(ex, null); }
            catch (SdkConnectionException ex) { failure = Classify(ex, null); }

            // Settle against live state: found = success for this caller.
            var subs = await SettleAsync(customerId, failure, op,
                l => l.Any(s => IsLive(s) && HandleOf(s) == handle));
            var live = subs.Where(s => IsLive(s) && HandleOf(s) == handle).OrderBy(s => s.Id).ToList();
            if (live.Count == 0)
            {
                if (failure is not null) throw ToException(failure);
                if (created is not null) return ToDto(created);
                throw new SubscriptionException(502, "Maxio did not return the created subscription.");
            }

            var winner = live[0];
            foreach (var dup in live.Skip(1)) // cross-instance race: keep the lowest id
                await TryCancelDuplicateAsync(dup, op);

            _logger.LogInformation("subscribe: {Branch}, user {UserId} sub {SubId} plan {Plan}",
                failure is null ? "created" : "settled after refusal or dropped call", user.Id, winner.Id, handle);
            return ToDto(winner);
        });
    }

    public async Task<SubscriptionDto> SwitchAsync(string username, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        using var op = new Op(ct);
        var user = await RequireUserAsync(username);
        var handle = await ValidatePlanAsync(planHandle, op);

        return await WithStripeAsync(user.Id, op, async () =>
        {
            var customerId = await FindCustomerIdAsync(user.Id, op.Read)
                ?? throw new SubscriptionException(404, "Subscription not found.");
            var owned = await FindOwnedAsync(customerId, subscriptionId, op.Read);

            if (IsLive(owned) && HandleOf(owned) == handle)
                return ToDto(owned);
            if (!IsLive(owned))
                throw new SubscriptionException(409, "The subscription has ended and cannot be switched.");

            Failure? failure = null;
            Subscription? migrated = null;
            try
            {
                var resp = await Limited(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true }
                        }
                    }, NoRetry, op.Write), op.Write);
                migrated = resp.Subscription;
            }
            catch (ApiException<MigrateSubscriptionProductError> ex)
            {
                failure = Classify(ex, ex.Error.Match(
                    onErrorListResponseModel: e => string.Join("; ", e.Errors),
                    otherwise: raw => Truncate(raw.ReadAsString())));
            }
            catch (ApiException ex) { failure = Classify(ex, null); }
            catch (SdkConnectionException ex) { failure = Classify(ex, null); }

            var now = (await SettleAsync(customerId, failure, op,
                l => l.Any(s => s.Id == subscriptionId && IsLive(s) && HandleOf(s) == handle))).FirstOrDefault(s => s.Id == subscriptionId);
            if (now is not null && IsLive(now) && HandleOf(now) == handle)
            {
                _logger.LogInformation("switch: {Branch}, user {UserId} sub {SubId} -> {Plan}",
                    failure is null ? "migrated" : "settled after refusal or dropped call", user.Id, subscriptionId, handle);
                return ToDto(now);
            }
            if (failure is not null) throw ToException(failure);
            return ToDto(migrated ?? now ?? owned);
        });
    }

    public async Task<SubscriptionDto> CancelAsync(string username, int subscriptionId, CancellationToken ct)
    {
        using var op = new Op(ct);
        var user = await RequireUserAsync(username);

        return await WithStripeAsync(user.Id, op, async () =>
        {
            var customerId = await FindCustomerIdAsync(user.Id, op.Read)
                ?? throw new SubscriptionException(404, "Subscription not found.");
            var owned = await FindOwnedAsync(customerId, subscriptionId, op.Read);
            if (!IsLive(owned))
                return ToDto(owned);

            Failure? failure = null;
            Subscription? canceled = null;
            try
            {
                var resp = await Limited(() => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, null, op.Write), op.Write);
                canceled = resp.Subscription;
            }
            catch (ApiException<CancelSubscriptionError> ex)
            {
                failure = Classify(ex, ex.Error.Match(
                    onCancelSubscriptionErrorResponse: e => e.Match(
                        onErrorListResponseModel: l => string.Join("; ", l.Errors),
                        onSingleErrorResponseModel: _ => "Maxio refused the cancellation.",
                        otherwise: _ => "Maxio refused the cancellation."),
                    onNoContent: _ => "Subscription not found at Maxio.",
                    otherwise: raw => Truncate(raw.ReadAsString())));
            }
            catch (ApiException ex) { failure = Classify(ex, null); }
            catch (SdkConnectionException ex) { failure = Classify(ex, null); }

            var now = (await SettleAsync(customerId, failure, op,
                l => l.Any(s => s.Id == subscriptionId && !IsLive(s)))).FirstOrDefault(s => s.Id == subscriptionId);
            if (now is not null && !IsLive(now))
            {
                _logger.LogInformation("cancel: {Branch}, user {UserId} sub {SubId}",
                    failure is null ? "canceled" : "settled after refusal or dropped call", user.Id, subscriptionId);
                return ToDto(now);
            }
            if (failure is not null) throw ToException(failure);
            return ToDto(canceled ?? now ?? owned);
        });
    }

    // ================= building blocks =================

    private async Task<ApplicationUser> RequireUserAsync(string username)
    {
        var user = await _userManager.FindByNameAsync(username);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    private async Task<T> WithStripeAsync<T>(string key, Op op, Func<Task<T>> body)
    {
        var gate = Stripes[(key.GetHashCode() & int.MaxValue) % Stripes.Length];
        await gate.WaitAsync(op.Read);
        try { return await body(); }
        finally { gate.Release(); }
    }

    /// <summary>Runs one Maxio call under the process-wide concurrency cap and translates read-side failures.</summary>
    private static async Task<T> Limited<T>(Func<Task<T>> call, CancellationToken token)
    {
        await MaxioGate.WaitAsync(token);
        try { return await call(); }
        finally { MaxioGate.Release(); }
    }

    /// <summary>A read: any SDK failure becomes a SubscriptionException (reads are never "unknown outcome").</summary>
    private async Task<T> ReadAsync<T>(Func<Task<T>> call, CancellationToken token)
    {
        try { return await Limited(call, token); }
        catch (ApiException ex) { throw ToException(Classify(ex, null)); }
        catch (SdkException ex) when (ex is not AuthSchemeException) { throw ToException(Classify(ex, null)); }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new SubscriptionException(502, "Billing provider unavailable.", ex);
        }
    }

    private async Task<(List<Product> Plans, bool Complete)> GetPlansAsync(Op op)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await ReadAsync(() => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PerPage,
                    }, null, op.Read), op.Read);
            }
            catch (SubscriptionException) when (page > 1) { return (all, false); }
            all.AddRange(items.Select(i => i.Product).Where(p => !string.IsNullOrEmpty(p.Handle)));
            if (items.Count < PerPage) return (all, true);
        }
        return (all, false);
    }

    private async Task<string> ValidatePlanAsync(string? planHandle, Op op)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");
        var (plans, complete) = await GetPlansAsync(op);
        if (plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            return planHandle;
        // a truncated list must never decide that a plan is not offered
        if (!complete) throw new SubscriptionException(503, "Plan list could not be fully read; try again.");
        throw new SubscriptionException(400, $"Unknown plan '{planHandle}'.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken token)
    {
        try
        {
            var resp = await Limited(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, null, token), token);
            return resp.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException ex) { throw ToException(Classify(ex, null)); }
        catch (SdkException ex) { throw ToException(Classify(ex, null)); }
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, Op op)
    {
        var existing = await FindCustomerIdAsync(user.Id, op.Read);
        if (existing is not null) return existing.Value;

        if (string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionException(422, "The account has no email address; a billing customer cannot be created.");

        var local = user.Email.Split('@')[0];
        Failure? failure = null;
        try
        {
            await Limited(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                    {
                        FirstName = local,
                        LastName = "Shopper",
                        Email = user.Email,
                        Reference = user.Id,
                    }
                }
            }, NoRetry, op.Write), op.Write);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            failure = Classify(ex, ex.Error.Match(
                onCustomerErrorResponseModel: _ => "Maxio rejected the customer.",
                otherwise: raw => Truncate(raw.ReadAsString())));
        }
        catch (ApiException ex) { failure = Classify(ex, null); }
        catch (SdkConnectionException ex) { failure = Classify(ex, null); }

        // Converge on one customer: lowest id among exact reference matches.
        int? settled = null;
        try
        {
            var found = await Limited(() => _client.Customers.ListCustomers(
                new ListCustomersRequest { Q = user.Id, PerPage = PerPage }, null, op.Write), op.Write);
            var ids = found.Where(c => c.Customer?.Reference == user.Id && c.Customer.Id is not null)
                .Select(c => c.Customer!.Id!.Value).OrderBy(i => i).ToList();
            if (ids.Count > 0) settled = ids[0];
            if (found.Count >= PerPage)
                _logger.LogWarning("customer convergence page was full for user {UserId}", user.Id);
        }
        catch (SdkException) { /* fall through to the by-reference read */ }

        settled ??= await FindCustomerIdAsync(user.Id, op.Write);
        if (settled is not null)
        {
            if (failure is not null)
                _logger.LogWarning("customer create settled after refusal or dropped call for user {UserId}", user.Id);
            return settled.Value;
        }
        throw ToException(failure ?? new Failure(502, "Maxio did not create the customer.", new InvalidOperationException()));
    }

    private async Task<List<Subscription>> GetSubscriptionsAsync(int customerId, CancellationToken token)
    {
        var list = await ReadAsync(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, null, token), token);
        return list.Select(r => r.Subscription).Where(s => s?.Id is not null).Select(s => s!).ToList();
    }

    /// <summary>
    /// Reads the customer's subscriptions after a write. When the write's outcome is unknown (dropped call or
    /// timeout) Maxio may still be carrying it out, so the read is repeated a few times before giving up.
    /// </summary>
    private async Task<List<Subscription>> SettleAsync(int customerId, Failure? failure, Op op, Func<List<Subscription>, bool> settled)
    {
        var subs = await GetSubscriptionsAsync(customerId, op.Write);
        if (failure?.Cause is not SdkConnectionException) return subs;
        for (var i = 0; i < 4 && !settled(subs); i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), op.Write);
            subs = await GetSubscriptionsAsync(customerId, op.Write);
        }
        return subs;
    }

    private async Task<Subscription?> FindLiveAsync(int customerId, string handle, CancellationToken token) =>
        (await GetSubscriptionsAsync(customerId, token))
            .Where(s => IsLive(s) && HandleOf(s) == handle).OrderBy(s => s.Id).FirstOrDefault();

    private async Task<Subscription> FindOwnedAsync(int customerId, int subscriptionId, CancellationToken token)
    {
        var s = (await GetSubscriptionsAsync(customerId, token)).FirstOrDefault(x => x.Id == subscriptionId);
        // not ours (or outside the configured family) looks like not found; never reveal other users' ids
        if (s is null || !InConfiguredFamily(s))
            throw new SubscriptionException(404, "Subscription not found.");
        return s;
    }

    private async Task TryCancelDuplicateAsync(Subscription dup, Op op)
    {
        try
        {
            await Limited(() => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = dup.Id!.Value }, null, op.Write), op.Write);
            _logger.LogWarning("canceled duplicate subscription {SubId} after race", dup.Id);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            _logger.LogWarning(ex, "could not cancel duplicate subscription {SubId}", dup.Id);
        }
    }

    // ---- helpers ----

    private bool InConfiguredFamily(Subscription s)
    {
        var fam = s.Product?.ProductFamily?.Handle;
        return s.Product is not null && (fam is null || string.Equals(fam, _settings.ProductFamilyHandle, StringComparison.Ordinal));
    }

    private static string? HandleOf(Subscription s) => s.Product?.Handle;

    private static bool IsLive(Subscription s)
    {
        var st = s.State;
        if (st is null) return true;
        return !(st == SubscriptionState.Canceled || st == SubscriptionState.Expired
              || st == SubscriptionState.FailedToCreate || st == SubscriptionState.TrialEnded);
    }

    private static PlanDto ToPlanDto(Product p) =>
        new(p.Handle!, p.Name, p.Description, p.PriceInCents, p.Interval, p.IntervalUnit?.Value);

    private static SubscriptionDto ToDto(Subscription s) =>
        new(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.Product?.PriceInCents, s.Product?.Interval,
            s.Product?.IntervalUnit?.Value, s.State?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt, s.CanceledAt);

    private static string Truncate(string? s) => s is null ? "" : s.Length <= 300 ? s : s[..300];

    private Failure Classify(SdkException ex, string? detail)
    {
        if (ex is ApiException api)
        {
            var code = (int)api.StatusCode;
            int? retry = null;
            if (api.Headers.RetryAfter?.Delta is { } d) retry = (int)d.TotalSeconds;
            _logger.LogWarning("Maxio call failed: HTTP {Status} {Method} {Detail}", code, ex.Method, detail);
            var msg = string.IsNullOrWhiteSpace(detail) ? "Billing provider refused the request." : detail!;
            return code switch
            {
                400 or 422 => new Failure(422, msg, ex),
                404 => new Failure(404, msg, ex),
                409 => new Failure(409, msg, ex),
                401 or 403 => new Failure(502, "Billing provider unavailable.", ex),
                429 => new Failure(503, "Billing provider is busy; try again shortly.", ex, retry ?? 5),
                >= 500 => new Failure(503, "Billing provider unavailable; try again shortly.", ex, retry ?? 5),
                _ => new Failure(502, "Billing provider returned an unexpected response.", ex),
            };
        }
        _logger.LogWarning(ex, "Maxio call outcome unknown: {Type}", ex.GetType().Name);
        return new Failure(503, "Billing provider did not answer; try again shortly.", ex, 5);
    }

    private static SubscriptionException ToException(Failure f) => new(f.Status, f.Message, f.Cause, f.RetryAfter);
}
