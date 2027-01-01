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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing backed subscriptions. Maxio is the record: nothing is stored locally.
/// Every write follows one order: read what the user holds -> write -> after a refusal/transport
/// failure/timeout read again; the error stands only when that read shows nothing.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    // Fixed-size lock set hashed from the user: serializes same-user repeats without per-user state.
    private static readonly SemaphoreSlim[] UserLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            var (products, truncated) = await ReadPlansAsync(cts.Token);
            return new SubscriptionPlanList(products.Select(ToPlan).ToList(), truncated);
        }
        catch (SdkException e) { throw Translate(e, "list plans"); }
    }

    private async Task<(List<Product> Items, bool Truncated)> ReadPlansAsync(CancellationToken ct)
    {
        var family = "handle:" + _settings.ProductFamilyHandle;
        return await PageAsync(async page =>
        {
            var list = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = family, Page = page, PerPage = PerPage },
                cancellationToken: ct);
            return (list.Select(r => r.Product).Where(p => p is { Handle: not null } && p.ArchivedAt is null).Select(p => p!).ToList(), list.Count);
        });
    }

    private static SubscriptionPlan ToPlan(Product p) =>
        new(p.Handle!, p.Name ?? p.Handle!, p.PriceInCents ?? 0, p.Interval ?? 1, p.IntervalUnit?.Value ?? "month");

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionSummary> SubscribeAsync(SubscriptionCaller caller, string planHandle, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cts = new CancellationTokenSource(Budget); // a write: the budget alone, not the caller's abort
        var token = cts.Token;
        using var _ = await LockAsync(caller.UserId, token);
        try
        {
            await RequirePlanAsync(planHandle, token);
            var customerId = await EnsureCustomerAsync(caller, token);

            var existing = await FindLiveAsync(customerId, planHandle, token);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe: reused subscription {SubscriptionId} on {Plan}", existing.Id, planHandle);
                return ToSummary(existing);
            }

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
                                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var cm) ? cm : null
                            }
                        }
                    }, cancellationToken: token);
                var sub = created.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no subscription.");
                _logger.LogInformation("Subscribe: created subscription {SubscriptionId} on {Plan}", sub.Id, planHandle);
                return ToSummary(sub);
            }
            catch (SdkException e) when (e is not AuthSchemeException)
            {
                _logger.LogWarning("Subscribe: write outcome uncertain ({Kind}); re-reading", e.GetType().Name);
                var again = await FindLiveAsync(customerId, planHandle, token);
                if (again is not null) return ToSummary(again);
                throw;
            }
        }
        catch (SdkException e) { throw Translate(e, "subscribe"); }
    }

    private async Task<int> EnsureCustomerAsync(SubscriptionCaller caller, CancellationToken ct)
    {
        var found = await FindCustomerAsync(caller.UserId, ct);
        if (found is not null) return found.Value;

        var (first, last) = DeriveNames(caller);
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
                            Email = caller.Email,
                            Reference = caller.UserId
                        }
                    }
                }, cancellationToken: ct);
            if (created.Customer?.Id is int id) return id;
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no customer.");
        }
        catch (SdkException e) when (e is not AuthSchemeException)
        {
            _logger.LogWarning("Customer create outcome uncertain ({Kind}); re-reading", e.GetType().Name);
            var again = await FindCustomerAsync(caller.UserId, ct);
            if (again is not null) return again.Value;
            throw;
        }
    }

    /// <summary>The customer for this reference, or null when Maxio answers 404. Any other failure propagates.</summary>
    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer?.Id;
        }
        catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Eshop identity stores no names: derive them from the email local part.</summary>
    public static (string First, string Last) DeriveNames(SubscriptionCaller caller)
    {
        var local = (caller.Email.Split('@')[0]);
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s.Substring(1);
        if (parts.Length >= 2) return (Cap(parts[0]), Cap(parts[^1]));
        if (parts.Length == 1) return (Cap(parts[0]), "Customer");
        return ("eShop", "Customer");
    }

    private async Task RequirePlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailure.InvalidPlan, "A plan handle is required.");
        var (plans, truncated) = await ReadPlansAsync(ct);
        if (plans.Any(p => p.Handle == planHandle)) return;
        throw truncated
            ? new SubscriptionException(SubscriptionFailure.Unavailable, "The plan list is incomplete; try again later.")
            : new SubscriptionException(SubscriptionFailure.InvalidPlan, $"'{planHandle}' is not an available plan.");
    }

    // ---------------------------------------------------------------- my subscriptions

    public async Task<SubscriptionSummaryList> ListMineAsync(SubscriptionCaller caller, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            var customerId = await FindCustomerAsync(caller.UserId, cts.Token);
            if (customerId is null) return new SubscriptionSummaryList(Array.Empty<SubscriptionSummary>(), false);
            var (subs, truncated) = await ReadSubscriptionsAsync(customerId.Value, cts.Token);
            return new SubscriptionSummaryList(subs.Select(ToSummary).ToList(), truncated);
        }
        catch (SdkException e) { throw Translate(e, "list subscriptions"); }
    }

    private async Task<(List<Subscription> Items, bool Truncated)> ReadSubscriptionsAsync(int customerId, CancellationToken ct) =>
        await PageAsync(async page =>
        {
            var list = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PerPage }, cancellationToken: ct);
            return (list.Select(r => r.Subscription)
                .Where(s => s?.Id is not null && InFamily(s.Product))
                .Select(s => s!).ToList(), list.Count);
        });

    private async Task<Subscription?> FindLiveAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var (subs, truncated) = await ReadSubscriptionsAsync(customerId, ct);
        var match = subs.FirstOrDefault(s => s.Product?.Handle == planHandle && IsLive(s));
        if (match is null && truncated)
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Subscription list is incomplete; try again later.");
        return match;
    }

    // ---------------------------------------------------------------- switch / cancel

    public async Task<SubscriptionSummary> SwitchPlanAsync(SubscriptionCaller caller, int subscriptionId, string planHandle, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cts = new CancellationTokenSource(Budget);
        var token = cts.Token;
        using var _ = await LockAsync(caller.UserId, token);
        try
        {
            var current = await OwnedAsync(caller, subscriptionId, token);
            await RequirePlanAsync(planHandle, token);
            if (current.Product?.Handle == planHandle && IsLive(current)) return ToSummary(current);
            if (!IsLive(current))
                throw new SubscriptionException(SubscriptionFailure.Conflict, "The subscription is not active.");

            try
            {
                var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, cancellationToken: token);
                var sub = r.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no subscription.");
                _logger.LogInformation("Switch: subscription {SubscriptionId} moved to {Plan}", subscriptionId, planHandle);
                return ToSummary(sub);
            }
            catch (SdkException e) when (e is not AuthSchemeException)
            {
                _logger.LogWarning("Switch: write outcome uncertain ({Kind}); re-reading", e.GetType().Name);
                var again = await OwnedAsync(caller, subscriptionId, token);
                if (again.Product?.Handle == planHandle && IsLive(again)) return ToSummary(again);
                throw;
            }
        }
        catch (SdkException e) { throw Translate(e, "switch plan"); }
    }

    public async Task<SubscriptionSummary> CancelAsync(SubscriptionCaller caller, int subscriptionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cts = new CancellationTokenSource(Budget);
        var token = cts.Token;
        using var _ = await LockAsync(caller.UserId, token);
        try
        {
            var current = await OwnedAsync(caller, subscriptionId, token);
            if (!IsLive(current)) return ToSummary(current);

            try
            {
                var r = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: token);
                _logger.LogInformation("Cancel: subscription {SubscriptionId} canceled", subscriptionId);
                return r.Subscription is { } s ? ToSummary(s) : ToSummary(await OwnedAsync(caller, subscriptionId, token));
            }
            catch (SdkException e) when (e is not AuthSchemeException)
            {
                _logger.LogWarning("Cancel: write outcome uncertain ({Kind}); re-reading", e.GetType().Name);
                var again = await OwnedAsync(caller, subscriptionId, token);
                if (!IsLive(again)) return ToSummary(again);
                throw;
            }
        }
        catch (SdkException e) { throw Translate(e, "cancel"); }
    }

    /// <summary>Reads the subscription and proves it belongs to the caller and to the configured family. Anything else is "not found".</summary>
    private async Task<Subscription> OwnedAsync(SubscriptionCaller caller, int subscriptionId, CancellationToken ct)
    {
        var notFound = new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
        var customerId = await FindCustomerAsync(caller.UserId, ct) ?? throw notFound;
        Subscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            throw notFound;
        }
        if (sub is null || sub.Customer?.Id != customerId || !InFamily(sub.Product)) throw notFound;
        return sub;
    }

    // ---------------------------------------------------------------- helpers

    private bool InFamily(Product? p) => p?.ProductFamily?.Handle == _settings.ProductFamilyHandle;

    private static bool IsLive(Subscription s)
    {
        var state = s.State?.Value;
        return state is not ("canceled" or "expired" or "failed_to_create");
    }

    private static SubscriptionSummary ToSummary(Subscription s) =>
        new(s.Id ?? 0, s.Product?.Handle ?? "", s.Product?.Name ?? "", s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
            s.State?.Value ?? "unknown", s.NextAssessmentAt);

    /// <summary>Walks pages until a short page; MaxPages is the provider-independent bound, reported as Truncated.</summary>
    private static async Task<(List<T> Items, bool Truncated)> PageAsync<T>(Func<int, Task<(List<T> Items, int RawCount)>> fetch)
    {
        var all = new List<T>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var (items, rawCount) = await fetch(page);
            all.AddRange(items);
            if (rawCount < PerPage) return (all, false);
        }
        return (all, true);
    }

    private static async Task<IDisposable> LockAsync(string userId, CancellationToken ct)
    {
        var gate = UserLocks[(uint)userId.GetHashCode() % UserLocks.Length];
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser : IDisposable
    {
        private SemaphoreSlim? _gate;
        public Releaser(SemaphoreSlim gate) => _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    /// <summary>Converts an SDK failure into one caller-safe failure type, keeping rejections distinct from outages.</summary>
    private SubscriptionException Translate(SdkException e, string action)
    {
        switch (e)
        {
            case SdkTimeoutException:
                _logger.LogError(e, "Maxio {Action} timed out", action);
                return new SubscriptionException(SubscriptionFailure.Timeout, "The billing system did not answer in time.", e);
            case SdkConnectionException:
                _logger.LogError(e, "Maxio {Action} unreachable", action);
                return new SubscriptionException(SubscriptionFailure.Unavailable, "The billing system is unreachable.", e);
            case AuthSchemeException:
                _logger.LogError(e, "Maxio {Action}: credentials problem", action);
                return new SubscriptionException(SubscriptionFailure.Unavailable, "The billing system is unavailable.", e);
            case ApiException a:
                {
                    var status = (int)a.StatusCode;
                    _logger.LogError("Maxio {Action} failed: HTTP {Status} ({Type})", action, status, e.GetType().Name);
                    if (status is 401 or 403 or 429 || status >= 500 || e is ResponseDeserializationException)
                        return new SubscriptionException(SubscriptionFailure.Unavailable, "The billing system is unavailable.", e);
                    if (status == 404)
                        return new SubscriptionException(SubscriptionFailure.NotFound, "Not found.", e);
                    return new SubscriptionException(SubscriptionFailure.Rejected, RejectionMessage(a), e);
                }
            default:
                return new SubscriptionException(SubscriptionFailure.Unavailable, "The billing system is unavailable.", e);
        }
    }

    private static string RejectionMessage(ApiException a)
    {
        string? detail = a switch
        {
            ApiException<CreateSubscriptionError> x => x.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null,
            ApiException<MigrateSubscriptionProductError> x => x.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null,
            ApiException<CancelSubscriptionError> x => x.Error.TryGetCancelSubscriptionErrorResponse(out var m) ? "The subscription cannot be canceled." : null,
            _ => null
        };
        return string.IsNullOrWhiteSpace(detail) ? "The billing system rejected the request." : detail!;
    }
}
