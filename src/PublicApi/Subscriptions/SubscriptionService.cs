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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscribe / switch / cancel on top of Maxio Advanced Billing (system of record).
/// Every write is sent once (no SDK retries); a repeat, a refusal or a dropped call is settled by re-reading
/// what the customer holds at Maxio, so one intent produces one live record and every caller gets the success.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _familyHandle;
    private readonly CollectionMethod? _collectionMethod;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly SemaphoreSlim _siteLimit = new(4); // Maxio allows 4 concurrent calls per site
    private readonly KeyedLock _userLocks = new();

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _familyHandle = settings.Value.ProductFamilyHandle!;
        CollectionMethod.TryGetKnownValue(
            string.IsNullOrWhiteSpace(settings.Value.PaymentCollectionMethod) ? "remittance" : settings.Value.PaymentCollectionMethod,
            out _collectionMethod);
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanListResult> ListPlansAsync(CancellationToken ct)
    {
        using var budget = new CallBudget(ct);
        var (products, truncated) = await FetchProductsAsync(includeArchived: false, budget.Read);
        var plans = products
            .Where(p => p.Handle is not null)
            .Select(p => new PlanView(p.Handle!, p.Name ?? p.Handle!, p.PriceInCents, Dollars(p.PriceInCents),
                Interval(p), p.Description))
            .ToList();
        return new PlanListResult(plans, truncated);
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionView> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken ct)
    {
        using var budget = new CallBudget(ct);
        await RequireOfferedPlanAsync(planHandle, budget.Read);

        using var _ = await _userLocks.AcquireAsync(shopper.Reference, budget.Write);

        var customerId = await EnsureCustomerAsync(shopper, budget);

        // Settle read: does the shopper already hold this plan? Then this request is a repeat — same success.
        var existing = await FindLivePlanAsync(customerId, planHandle, budget.Read);
        if (existing is not null)
        {
            _logger.LogInformation("Subscribe repeat settled by read; plan {Plan}", planHandle);
            return ToView(existing);
        }

        Subscription created;
        try
        {
            var response = await Write(budget, ct2 => _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = _collectionMethod,
                        }
                    }
                }, NoRetry, ct2));
            created = response.Subscription!;
        }
        catch (ProviderFailure failure)
        {
            // Refused, 5xx or dropped: the write may still have landed. Read again before reporting anything.
            var settled = await TrySettleAsync(() => FindLivePlanAsync(customerId, planHandle, budget.Read));
            if (settled is not null)
            {
                _logger.LogWarning("Subscribe outcome recovered by read after {Kind}", failure.Kind);
                return ToView(settled);
            }
            throw failure.ToCaller(_logger, "subscribe");
        }

        if (!IsLive(created) || created.Product?.Handle != planHandle)
        {
            _logger.LogError("Subscription {Id} created in unexpected state {State} / plan {Plan}", created.Id, created.State?.Value, created.Product?.Handle);
            throw new SubscriptionException(HttpStatusCode.BadGateway, "The subscription could not be activated.");
        }
        _logger.LogInformation("Subscribed {Id} to {Plan} state {State}", created.Id, planHandle, created.State?.Value);
        return ToView(created);
    }

    // --------------------------------------------------------- my subscriptions

    public async Task<SubscriptionListResult> ListMineAsync(Shopper shopper, CancellationToken ct)
    {
        using var budget = new CallBudget(ct);
        var customerId = await FindCustomerIdAsync(shopper, budget.Read);
        if (customerId is null) return new SubscriptionListResult(Array.Empty<SubscriptionView>(), false);

        var (subs, subsTruncated) = await FetchSubscriptionsAsync(customerId.Value, budget.Read);
        var (products, productsTruncated) = await FetchProductsAsync(includeArchived: true, budget.Read);
        var familyHandles = products.Select(p => p.Handle).Where(h => h is not null).ToHashSet();
        var mine = subs.Where(s => s.Product?.Handle is { } h && familyHandles.Contains(h)).Select(ToView).ToList();
        return new SubscriptionListResult(mine, subsTruncated || productsTruncated);
    }

    // --------------------------------------------------------------- switch

    public async Task<SubscriptionView> SwitchAsync(Shopper shopper, int subscriptionId, string planHandle, CancellationToken ct)
    {
        using var budget = new CallBudget(ct);
        await RequireOfferedPlanAsync(planHandle, budget.Read);

        using var _ = await _userLocks.AcquireAsync(shopper.Reference, budget.Write);

        var customerId = await FindCustomerIdAsync(shopper, budget.Read) ?? throw NotFound();
        var current = await RequireOwnedAsync(customerId, subscriptionId, budget.Read);

        if (current.Product?.Handle == planHandle && IsLive(current))
            return ToView(current); // already there: repeat of the same intent
        if (!IsLive(current))
            throw new SubscriptionException(HttpStatusCode.Conflict, "Only an active subscription can switch plans.");

        Subscription migrated;
        try
        {
            var response = await Write(budget, ct2 => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                    }
                }, NoRetry, ct2));
            migrated = response.Subscription!;
        }
        catch (ProviderFailure failure)
        {
            var settled = await TrySettleAsync(async () =>
            {
                var s = await RequireOwnedAsync(customerId, subscriptionId, budget.Read);
                return s.Product?.Handle == planHandle && IsLive(s) ? s : null;
            });
            if (settled is not null)
            {
                _logger.LogWarning("Switch outcome recovered by read after {Kind}", failure.Kind);
                return ToView(settled);
            }
            throw failure.ToCaller(_logger, "switch");
        }

        if (migrated.Product?.Handle != planHandle)
        {
            _logger.LogError("Subscription {Id} not on {Plan} after migration (on {Actual})", subscriptionId, planHandle, migrated.Product?.Handle);
            throw new SubscriptionException(HttpStatusCode.BadGateway, "The plan change could not be confirmed.");
        }
        _logger.LogInformation("Switched {Id} to {Plan}", subscriptionId, planHandle);
        return ToView(migrated);
    }

    // --------------------------------------------------------------- cancel

    public async Task<SubscriptionView> CancelAsync(Shopper shopper, int subscriptionId, CancellationToken ct)
    {
        using var budget = new CallBudget(ct);
        using var _ = await _userLocks.AcquireAsync(shopper.Reference, budget.Write);

        var customerId = await FindCustomerIdAsync(shopper, budget.Read) ?? throw NotFound();
        var current = await RequireOwnedAsync(customerId, subscriptionId, budget.Read);
        if (IsCanceled(current)) return ToView(current); // repeat

        Subscription canceled;
        try
        {
            var response = await Write(budget, ct2 => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, ct2));
            canceled = response.Subscription!;
        }
        catch (ProviderFailure failure)
        {
            var settled = await TrySettleAsync(async () =>
            {
                var s = await RequireOwnedAsync(customerId, subscriptionId, budget.Read);
                return IsCanceled(s) ? s : null;
            });
            if (settled is not null)
            {
                _logger.LogWarning("Cancel outcome recovered by read after {Kind}", failure.Kind);
                return ToView(settled);
            }
            throw failure.ToCaller(_logger, "cancel");
        }

        _logger.LogInformation("Canceled {Id}, state {State}", subscriptionId, canceled.State?.Value);
        return ToView(canceled);
    }

    // ------------------------------------------------------------- helpers

    private static SubscriptionException NotFound() => new(HttpStatusCode.NotFound, "Subscription not found.");

    private async Task RequireOfferedPlanAsync(string planHandle, CancellationToken readToken)
    {
        var (products, truncated) = await FetchProductsAsync(includeArchived: false, readToken);
        if (products.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;
        if (truncated)
            throw new SubscriptionException(HttpStatusCode.ServiceUnavailable, "The plan catalog could not be read completely; try again.", retryable: true);
        throw new SubscriptionException(HttpStatusCode.BadRequest, "Unknown plan.");
    }

    private async Task<Subscription> RequireOwnedAsync(int customerId, int subscriptionId, CancellationToken readToken)
    {
        var (subs, truncated) = await FetchSubscriptionsAsync(customerId, readToken);
        var hit = subs.FirstOrDefault(s => s.Id == subscriptionId);
        if (hit is not null) return hit;
        if (truncated)
            throw new SubscriptionException(HttpStatusCode.ServiceUnavailable, "Subscriptions could not be read completely; try again.", retryable: true);
        throw NotFound();
    }

    private async Task<Subscription?> FindLivePlanAsync(int customerId, string planHandle, CancellationToken readToken)
    {
        var (subs, truncated) = await FetchSubscriptionsAsync(customerId, readToken);
        var hit = subs.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle);
        if (hit is null && truncated)
            throw new SubscriptionException(HttpStatusCode.ServiceUnavailable, "Subscriptions could not be read completely; try again.", retryable: true);
        return hit;
    }

    /// <summary>Runs a settle read; if the read itself fails the original failure stands (null).</summary>
    private async Task<T?> TrySettleAsync<T>(Func<Task<T>> read)
    {
        try { return await read(); }
        catch (Exception ex) when (ex is ProviderFailure or SubscriptionException)
        {
            _logger.LogWarning(ex, "Settle read failed");
            return default;
        }
    }

    private async Task<int?> FindCustomerIdAsync(Shopper shopper, CancellationToken readToken)
    {
        try
        {
            var r = await Read(readToken, ct2 => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = shopper.Reference }, cancellationToken: ct2));
            return r.Customer?.Id;
        }
        catch (ProviderFailure f) when (f.Kind == FailureKind.NotFound)
        {
            return null;
        }
        catch (ProviderFailure f)
        {
            throw f.ToCaller(_logger, "customer lookup");
        }
    }

    private async Task<int> EnsureCustomerAsync(Shopper shopper, CallBudget budget)
    {
        var id = await FindCustomerIdAsync(shopper, budget.Read);
        if (id is not null) return id.Value;

        try
        {
            var created = await Write(budget, ct2 => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = shopper.FirstName,
                            LastName = shopper.LastName,
                            Email = shopper.Email,
                            Reference = shopper.Reference,
                        }
                    }
                }, NoRetry, ct2));
            if (created.Customer?.Id is { } newId) return newId;
        }
        catch (ProviderFailure failure)
        {
            // duplicate reference (a concurrent create) or dropped call: the read settles it
            var settled = await TrySettleAsync(async () => (await FindCustomerIdAsync(shopper, budget.Read)) is { } i ? (int?)i : null);
            if (settled is not null) return settled.Value;
            throw failure.ToCaller(_logger, "customer create");
        }
        throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing is temporarily unavailable.");
    }

    private async Task<(List<Product> Items, bool Truncated)> FetchProductsAsync(bool includeArchived, CancellationToken token)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await ReadOrThrow(token, ct2 => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _familyHandle,
                    Page = page,
                    PerPage = PerPage,
                    IncludeArchived = includeArchived ? true : null,
                }, cancellationToken: ct2), "plan list");
            all.AddRange(batch.Select(b => b.Product).Where(p => p is not null)!);
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private async Task<(List<Subscription> Items, bool Truncated)> FetchSubscriptionsAsync(int customerId, CancellationToken token)
    {
        var all = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await ReadOrThrow(token, ct2 => _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PerPage }, cancellationToken: ct2), "subscription list");
            all.AddRange(batch.Select(b => b.Subscription).Where(s => s is not null)!);
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private async Task<T> ReadOrThrow<T>(CancellationToken token, Func<CancellationToken, Task<T>> call, string what)
    {
        try { return await Read(token, call); }
        catch (ProviderFailure f) { throw f.ToCaller(_logger, what); }
    }

    private Task<T> Read<T>(CancellationToken token, Func<CancellationToken, Task<T>> call) => Guarded(token, call);

    private Task<T> Write<T>(CallBudget budget, Func<CancellationToken, Task<T>> call) => Guarded(budget.Write, call);

    private async Task<T> Guarded<T>(CancellationToken token, Func<CancellationToken, Task<T>> call)
    {
        try
        {
            await _siteLimit.WaitAsync(token);
        }
        catch (Exception ex) when (ProviderFailure.TryTranslate(ex, token, out var waitFailure))
        {
            throw waitFailure;
        }
        try
        {
            return await call(token);
        }
        catch (Exception ex) when (ProviderFailure.TryTranslate(ex, token, out var failure))
        {
            throw failure;
        }
        finally
        {
            _siteLimit.Release();
        }
    }

    private static bool IsLive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;
    private static bool IsCanceled(Subscription s) => s.State == SubscriptionState.Canceled;
    private static decimal? Dollars(long? cents) => cents is null ? null : cents.Value / 100m;

    private static string Interval(Product p) =>
        p.Interval is { } n && p.IntervalUnit is { } u ? $"{n} {u.Value}" : "";

    private static SubscriptionView ToView(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.Product?.PriceInCents,
        Dollars(s.Product?.PriceInCents),
        s.Product is null ? "" : Interval(s.Product),
        s.State?.Value,
        s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        s.CanceledAt);
}

/// <summary>Whole-call budget. Reads follow the caller's abort too; writes run on the budget alone so a hang-up never cuts one.</summary>
internal sealed class CallBudget : IDisposable
{
    private readonly CancellationTokenSource _write = new(TimeSpan.FromSeconds(25));
    private readonly CancellationTokenSource _read;

    public CallBudget(CancellationToken caller)
    {
        _read = CancellationTokenSource.CreateLinkedTokenSource(caller);
        _read.CancelAfter(TimeSpan.FromSeconds(25));
    }

    public CancellationToken Read => _read.Token;
    public CancellationToken Write => _write.Token;

    public void Dispose() { _read.Dispose(); _write.Dispose(); }
}

/// <summary>Per-key async lock with cleanup (no unbounded growth, always released).</summary>
internal sealed class KeyedLock
{
    private readonly Dictionary<string, (SemaphoreSlim Gate, int Count)> _locks = new();

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct)
    {
        SemaphoreSlim gate;
        lock (_locks)
        {
            _locks.TryGetValue(key, out var e);
            gate = e.Gate ?? new SemaphoreSlim(1, 1);
            _locks[key] = (gate, e.Count + 1);
        }
        try { await gate.WaitAsync(ct); }
        catch { Release(key, gate, held: false); throw; }
        return new Releaser(() => Release(key, gate, held: true));
    }

    private void Release(string key, SemaphoreSlim gate, bool held)
    {
        if (held) gate.Release();
        lock (_locks)
        {
            var e = _locks[key];
            if (e.Count <= 1) _locks.Remove(key); else _locks[key] = (e.Gate, e.Count - 1);
        }
    }

    private sealed class Releaser : IDisposable
    {
        private Action? _a;
        public Releaser(Action a) => _a = a;
        public void Dispose() => Interlocked.Exchange(ref _a, null)?.Invoke();
    }
}

internal enum FailureKind { NotFound, Rejected, Unavailable, Upstream }

/// <summary>An SDK failure classified once, in one place. Internal: it never reaches the caller as-is.</summary>
internal sealed class ProviderFailure : Exception
{
    public FailureKind Kind { get; }
    public int? Status { get; }

    private ProviderFailure(FailureKind kind, int? status, string message, Exception inner) : base(message, inner)
    {
        Kind = kind;
        Status = status;
    }

    public static bool TryTranslate(Exception ex, CancellationToken token, out ProviderFailure failure)
    {
        switch (ex)
        {
            case OperationCanceledException when !token.IsCancellationRequested:
                failure = new(FailureKind.Unavailable, null, "timeout", ex); return true;
            case OperationCanceledException:
                failure = null!; return false; // the caller's own cancellation passes through
            case ApiException api:
                failure = FromApi(api); return true;
            case SdkException sdk when sdk is AuthSchemeException:
                failure = new(FailureKind.Upstream, null, "credentials", ex); return true;
            case SdkException:
                failure = new(FailureKind.Unavailable, null, ex.GetType().Name, ex); return true;
            default:
                failure = null!; return false;
        }
    }

    private static ProviderFailure FromApi(ApiException api)
    {
        var status = (int)api.StatusCode;
        if (api is ResponseDeserializationException)
            return status is >= 200 and < 300
                ? new(FailureKind.Unavailable, status, "unreadable success body (outcome unknown)", api)
                : new(FailureKind.Upstream, status, "unreadable error body", api);
        if (status == 404) return new(FailureKind.NotFound, status, "not found", api);
        if (status is 401 or 403) return new(FailureKind.Upstream, status, "credentials rejected", api);
        if (status is 408 or 425 or 429 or >= 500) return new(FailureKind.Unavailable, status, "provider unavailable", api);
        return new(FailureKind.Rejected, status, ErrorText(api), api);
    }

    private static string ErrorText(ApiException api)
    {
        string? text = api switch
        {
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors) : null,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? "The billing system rejected the request." : text;
    }

    public SubscriptionException ToCaller(ILogger logger, string operation)
    {
        var level = Kind == FailureKind.Rejected || Kind == FailureKind.NotFound ? LogLevel.Warning : LogLevel.Error;
        logger.Log(level, InnerException, "Maxio {Operation} failed: {Kind} status {Status}: {Detail}", operation, Kind, Status, Message);
        return Kind switch
        {
            FailureKind.NotFound => new SubscriptionException(HttpStatusCode.NotFound, "Not found.", inner: this),
            FailureKind.Rejected => new SubscriptionException(HttpStatusCode.UnprocessableEntity, Message, inner: this),
            FailureKind.Unavailable => new SubscriptionException(HttpStatusCode.ServiceUnavailable, "Billing is temporarily unavailable; try again.", retryable: true, inner: this),
            _ => new SubscriptionException(HttpStatusCode.BadGateway, "Billing is unavailable.", inner: this),
        };
    }
}
