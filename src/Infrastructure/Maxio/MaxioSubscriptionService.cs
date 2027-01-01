using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing (system of record).
/// Every write follows: read what the user holds -> write -> after any failure, read again.
/// No state is kept per user: races are serialized by a fixed set of striped locks.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PlansPerPage = 200;      // provider maximum
    private const int MaxPlanPages = 10;       // ceiling; hitting it marks the catalog incomplete
    private const int LockStripes = 64;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(15);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, LockStripes).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CallBudget);
        return await ReadPlansAsync(cts.Token);
    }

    private async Task<SubscriptionPlanCatalog> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var complete = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await Call(() => _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlansPerPage,
                }, cancellationToken: ct));

            foreach (var item in batch)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null) continue;
                plans.Add(new SubscriptionPlan(p.Handle, p.Name ?? p.Handle, p.Description, p.PriceInCents, p.Interval, p.IntervalUnit?.Value));
            }

            if (batch.Count < PlansPerPage) { complete = true; break; }
        }
        return new SubscriptionPlanCatalog(plans, complete);
    }

    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailureKind.Invalid, "A plan handle is required.");
        var catalog = await ReadPlansAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (!catalog.IsComplete)
            throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "The plan list could not be fully read; cannot confirm the plan.");
        throw new SubscriptionException(SubscriptionFailureKind.Invalid, $"Plan '{planHandle}' is not offered.");
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionView> SubscribeAsync(SubscriberIdentity user, string? planHandle, CancellationToken cancellationToken)
    {
        // A write: runs on the call budget, not on the caller's abort token.
        using var cts = new CancellationTokenSource(CallBudget);
        var ct = cts.Token;
        using var _ = await LockAsync(user.UserId, ct);

        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var customerId = await EnsureCustomerAsync(user, ct);

        var held = FindLive(await ListSubscriptionsAsync(customerId, ct), plan.Handle);
        if (held is not null) return ToView(held);

        try
        {
            var created = await Call(() => _client.Subscriptions.CreateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            // No card is captured by this API: invoice-based collection, so signup needs no payment profile.
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                        },
                    },
                }, cancellationToken: ct));
            var sub = created.Subscription ?? throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing system returned no subscription.");
            _logger.LogInformation("Subscribed customer {CustomerId} to {Plan} (subscription {SubscriptionId})", customerId, plan.Handle, sub.Id);
            return ToView(sub);
        }
        catch (SubscriptionException ex)
        {
            // Outcome may be unknown (timeout/refusal after acting): read again before failing.
            _logger.LogWarning(ex, "CreateSubscription failed ({Kind}); reconciling by reading the customer's subscriptions", ex.Kind);
            using var rc = new CancellationTokenSource(ReconcileBudget);
            var again = FindLive(await ListSubscriptionsAsync(customerId, rc.Token), plan.Handle);
            if (again is not null) return ToView(again);
            throw;
        }
    }

    // ------------------------------------------------------- my subscriptions

    public async Task<IReadOnlyList<SubscriptionView>> GetMySubscriptionsAsync(SubscriberIdentity user, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CallBudget);
        var customerId = await FindCustomerIdAsync(user, cts.Token);
        if (customerId is null) return Array.Empty<SubscriptionView>();
        var subs = await ListSubscriptionsAsync(customerId.Value, cts.Token);
        return subs.Select(ToView).ToList();
    }

    // --------------------------------------------------------------- switch

    public async Task<SubscriptionView> SwitchPlanAsync(SubscriberIdentity user, int subscriptionId, string planHandle, CancellationToken cancellationToken)
    {
        using var cts = new CancellationTokenSource(CallBudget);
        var ct = cts.Token;
        using var _ = await LockAsync("sub:" + subscriptionId, ct);

        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var current = await ReadOwnedSubscriptionAsync(user, subscriptionId, ct);

        if (IsLive(current) && current.Product?.Handle == plan.Handle) return ToView(current);
        if (!IsLive(current))
            throw new SubscriptionException(SubscriptionFailureKind.Invalid, "Only an active subscription can be moved to another plan.");

        try
        {
            var migrated = await Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                    },
                }, cancellationToken: ct));
            var sub = migrated.Subscription ?? throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing system returned no subscription.");
            _logger.LogInformation("Subscription {SubscriptionId} moved to {Plan}", subscriptionId, plan.Handle);
            return ToView(sub);
        }
        catch (SubscriptionException ex)
        {
            _logger.LogWarning(ex, "Migrate failed ({Kind}); reconciling by reading the subscription", ex.Kind);
            using var rc = new CancellationTokenSource(ReconcileBudget);
            var again = await ReadSubscriptionAsync(subscriptionId, rc.Token);
            if (again is not null && again.Product?.Handle == plan.Handle) return ToView(again);
            throw;
        }
    }

    // --------------------------------------------------------------- cancel

    public async Task<SubscriptionView> CancelAsync(SubscriberIdentity user, int subscriptionId, CancellationToken cancellationToken)
    {
        using var cts = new CancellationTokenSource(CallBudget);
        var ct = cts.Token;
        using var _ = await LockAsync("sub:" + subscriptionId, ct);

        var current = await ReadOwnedSubscriptionAsync(user, subscriptionId, ct);
        if (IsCanceled(current)) return ToView(current);

        try
        {
            var cancelled = await Call(() => _client.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct));
            var sub = cancelled.Subscription ?? throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing system returned no subscription.");
            _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
            return ToView(sub);
        }
        catch (SubscriptionException ex)
        {
            _logger.LogWarning(ex, "Cancel failed ({Kind}); reconciling by reading the subscription", ex.Kind);
            using var rc = new CancellationTokenSource(ReconcileBudget);
            var again = await ReadSubscriptionAsync(subscriptionId, rc.Token);
            if (again is not null && IsCanceled(again)) return ToView(again);
            throw;
        }
    }

    // -------------------------------------------------------------- helpers

    private async Task<int?> FindCustomerIdAsync(SubscriberIdentity user, CancellationToken ct)
    {
        try
        {
            var resp = await Call(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = user.UserId }, cancellationToken: ct));
            return resp.Customer.Id;
        }
        catch (SubscriptionException ex) when (ex.Kind == SubscriptionFailureKind.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(SubscriberIdentity user, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(user, ct);
        if (existing is not null) return existing.Value;

        var local = user.Email.Split('@')[0];
        try
        {
            var created = await Call(() => _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? user.UserName : local,
                            LastName = "Shopper",
                            Email = user.Email,
                            Reference = user.UserId,   // one fixed value per user, never per plan
                        },
                    },
                }, cancellationToken: ct));
            if (created.Customer.Id is int id) return id;
            throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing system returned a customer without an id.");
        }
        catch (SubscriptionException ex)
        {
            _logger.LogWarning(ex, "CreateCustomer failed ({Kind}); reconciling by reading the customer", ex.Kind);
            using var rc = new CancellationTokenSource(ReconcileBudget);
            var again = await FindCustomerIdAsync(user, rc.Token);
            if (again is not null) return again.Value;
            throw;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var resp = await Call(() => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        // Component-only subscriptions have no Product and are not plans of this application.
        return resp.Select(r => r.Subscription).Where(s => s is not null && s.Product is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var resp = await Call(() => _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct));
            return resp.Subscription;
        }
        catch (SubscriptionException ex) when (ex.Kind == SubscriptionFailureKind.NotFound)
        {
            return null;
        }
    }

    /// <summary>Reads a subscription and proves it belongs to the caller. Anything else is reported as not found.</summary>
    private async Task<Subscription> ReadOwnedSubscriptionAsync(SubscriberIdentity user, int subscriptionId, CancellationToken ct)
    {
        var notFound = new SubscriptionException(SubscriptionFailureKind.NotFound, "Subscription not found.");
        var customerId = await FindCustomerIdAsync(user, ct) ?? throw notFound;
        var sub = await ReadSubscriptionAsync(subscriptionId, ct) ?? throw notFound;
        if (sub.Customer?.Id != customerId) throw notFound;
        return sub;
    }

    private static bool IsLive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;
    private static bool IsCanceled(Subscription s) => s.State == SubscriptionState.Canceled;

    private static Subscription? FindLive(IEnumerable<Subscription> subs, string planHandle) =>
        subs.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle);

    private static SubscriptionView ToView(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.Product?.PriceInCents ?? s.ProductPriceInCents,
        s.State?.Value,
        IsCanceled(s) ? null : s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        s.CurrentPeriodEndsAt,
        s.CanceledAt);

    private async Task<IDisposable> LockAsync(string key, CancellationToken ct)
    {
        var gate = _locks[(int)((uint)StringComparer.Ordinal.GetHashCode(key) % LockStripes)];
        try { await gate.WaitAsync(ct); }
        catch (OperationCanceledException) { throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "Timed out waiting for a concurrent request."); }
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    /// <summary>The single boundary where SDK failures become <see cref="SubscriptionException"/>.</summary>
    private async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)   // typed errors, raw errors and ResponseDeserializationException alike
        {
            var status = (int)ex.StatusCode;
            var detail = Detail(ex);
            _logger.LogWarning("Maxio answered HTTP {Status} for {Method}: {Detail}", status, ex.Method, detail);
            var kind = ex is ResponseDeserializationException || status is 401 or 403 or 429 or >= 500 ? SubscriptionFailureKind.Unavailable
                : status == 404 ? SubscriptionFailureKind.NotFound
                : SubscriptionFailureKind.Invalid;
            var message = kind switch
            {
                SubscriptionFailureKind.Unavailable => "The billing system is unavailable.",
                SubscriptionFailureKind.NotFound => "Not found.",
                _ => string.IsNullOrEmpty(detail) ? "The billing system rejected the request." : detail,
            };
            throw new SubscriptionException(kind, message, status, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "The billing system did not answer in time.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "The billing system is unreachable.", null, ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "The billing system is not configured correctly.", null, ex);
        }
    }

    private static string? Detail(ApiException ex)
    {
        IReadOnlyList<string>? errors = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m): errors = m.Errors; break;
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m): errors = m.Errors; break;
            case ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out var m): return "Customer was rejected.";
            case ApiException<RawError> e: return null;
        }
        return errors is null ? null : string.Join("; ", errors);
    }
}
