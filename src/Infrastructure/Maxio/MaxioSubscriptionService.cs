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
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing (system of record).
///
/// Repeats and unknown outcomes are settled by a live read of what the shopper holds in Maxio:
/// before every write (already done? answer with it, no write) and again after a refused or dropped write.
/// Writes are sent exactly once (SDK retries off); only the reads are retried.
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    // Striped locks: serialise a single user's mutations inside this instance without holding per-user state.
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---- plans ---------------------------------------------------------------------------------------------

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Budget(ct);
        return await Guard(() => ReadPlansAsync(cts.Token));
    }

    private async Task<SubscriptionPlanList> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { truncated = true; break; }

            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlansPerPage
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item?.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new SubscriptionPlan(p.Handle, p.Name ?? p.Handle, p.Description, cents, cents / 100m,
                    p.Interval, p.IntervalUnit?.Value));
            }

            if (items.Count < PlansPerPage) break;
        }
        return new SubscriptionPlanList(plans, truncated);
    }

    /// <summary>Invariant: a plan handle must be one the plans list returns. A cut-short list is a provider failure.</summary>
    private async Task EnsureOfferedAsync(string planHandle, CancellationToken ct)
    {
        var list = await ReadPlansAsync(ct);
        if (list.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;
        if (list.Truncated)
            throw new SubscriptionException(SubscriptionFailureKind.ProviderUnavailable, "The plan list is incomplete; try again later.");
        throw new SubscriptionException(SubscriptionFailureKind.InvalidPlan, $"'{planHandle}' is not an available plan.");
    }

    // ---- reads ---------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<UserSubscription>> ListMineAsync(SubscriberIdentity who, CancellationToken ct)
    {
        using var cts = Budget(ct);
        return await Guard(async () =>
        {
            var customerId = await FindCustomerIdAsync(who.Reference, cts.Token);
            if (customerId is null) return (IReadOnlyList<UserSubscription>)Array.Empty<UserSubscription>();
            return await ReadSubscriptionsAsync(customerId.Value, cts.Token);
        });
    }

    // ---- subscribe -----------------------------------------------------------------------------------------

    public async Task<UserSubscription> SubscribeAsync(SubscriberIdentity who, string planHandle, CancellationToken ct)
    {
        // A write runs on the call budget, not the caller's abort token: a hang-up never cuts it mid-flight.
        using var cts = new CancellationTokenSource(CallBudget);
        var token = cts.Token;
        return await Guard(async () =>
        {
            await EnsureOfferedAsync(planHandle, token);

            await using var _ = await LockAsync(who.Reference, token);

            var customerId = await EnsureCustomerAsync(who, token);

            var held = await ReadSubscriptionsAsync(customerId, token);
            var existing = held.FirstOrDefault(s => IsLive(s) && s.PlanHandle == planHandle);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe {User} {Plan}: already held as {Subscription}", who.Reference, planHandle, existing.SubscriptionId);
                return existing;
            }

            long? createdId = null;
            try
            {
                var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            // No card capture in this API: invoice the customer (remittance) rather than charge a card on file.
                            PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
                        }
                    }
                }, NoRetry, token);
                createdId = created.Subscription?.Id;
            }
            catch (Exception ex) when (IsProviderFailure(ex))
            {
                _logger.LogWarning(ex, "Subscribe {User} {Plan}: write did not complete cleanly ({Status}); settling by read",
                    who.Reference, planHandle, StatusOf(ex));
                var settled = (await ReadSubscriptionsAsync(customerId, token))
                    .FirstOrDefault(s => IsLive(s) && s.PlanHandle == planHandle);
                if (settled is not null) return settled;
                throw;
            }

            // Confirm from the live record: plan / price / state / next billing date.
            var after = await ReadSubscriptionsAsync(customerId, token);
            var result = createdId is not null
                ? after.FirstOrDefault(s => s.SubscriptionId == createdId)
                : after.FirstOrDefault(s => IsLive(s) && s.PlanHandle == planHandle);
            if (result is null)
                throw new SubscriptionException(SubscriptionFailureKind.ProviderError, "The new subscription could not be confirmed.");
            _logger.LogInformation("Subscribe {User} {Plan}: created {Subscription}", who.Reference, planHandle, result.SubscriptionId);
            return result;
        });
    }

    // ---- switch --------------------------------------------------------------------------------------------

    public async Task<UserSubscription> SwitchPlanAsync(SubscriberIdentity who, long subscriptionId, string planHandle, CancellationToken ct)
    {
        using var cts = new CancellationTokenSource(CallBudget);
        var token = cts.Token;
        return await Guard(async () =>
        {
            await EnsureOfferedAsync(planHandle, token);

            await using var _ = await LockAsync(who.Reference, token);

            var customerId = await FindCustomerIdAsync(who.Reference, token) ?? throw NotFound();
            var current = await FindOwnedAsync(customerId, subscriptionId, token);

            if (current.PlanHandle == planHandle && IsLive(current)) return current;
            if (!IsActiveOrTrialing(current))
                throw new SubscriptionException(SubscriptionFailureKind.Conflict, "Only an active subscription can change plan.");

            try
            {
                await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = checked((int)subscriptionId),
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                    }
                }, NoRetry, token);
            }
            catch (Exception ex) when (IsProviderFailure(ex))
            {
                _logger.LogWarning(ex, "Switch {User} {Subscription}->{Plan}: write did not complete cleanly ({Status}); settling by read",
                    who.Reference, subscriptionId, planHandle, StatusOf(ex));
                var settled = await FindOwnedAsync(customerId, subscriptionId, token);
                if (settled.PlanHandle == planHandle && IsLive(settled)) return settled;
                throw;
            }

            var after = await FindOwnedAsync(customerId, subscriptionId, token);
            _logger.LogInformation("Switch {User} {Subscription}->{Plan}: now {Actual}", who.Reference, subscriptionId, planHandle, after.PlanHandle);
            return after;
        });
    }

    // ---- cancel --------------------------------------------------------------------------------------------

    public async Task<UserSubscription> CancelAsync(SubscriberIdentity who, long subscriptionId, CancellationToken ct)
    {
        using var cts = new CancellationTokenSource(CallBudget);
        var token = cts.Token;
        return await Guard(async () =>
        {
            await using var _ = await LockAsync(who.Reference, token);

            var customerId = await FindCustomerIdAsync(who.Reference, token) ?? throw NotFound();
            var current = await FindOwnedAsync(customerId, subscriptionId, token);
            if (IsCanceled(current)) return current;

            try
            {
                await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = checked((int)subscriptionId)
                }, NoRetry, token);
            }
            catch (Exception ex) when (IsProviderFailure(ex))
            {
                _logger.LogWarning(ex, "Cancel {User} {Subscription}: write did not complete cleanly ({Status}); settling by read",
                    who.Reference, subscriptionId, StatusOf(ex));
                var settled = await FindOwnedAsync(customerId, subscriptionId, token);
                if (IsCanceled(settled)) return settled;
                throw;
            }

            var after = await FindOwnedAsync(customerId, subscriptionId, token);
            _logger.LogInformation("Cancel {User} {Subscription}: now {State}", who.Reference, subscriptionId, after.State);
            return after;
        });
    }

    // ---- helpers -------------------------------------------------------------------------------------------

    private static SubscriptionException NotFound() =>
        new(SubscriptionFailureKind.NotFound, "Subscription not found.");

    private async Task<UserSubscription> FindOwnedAsync(int customerId, long subscriptionId, CancellationToken ct)
    {
        var subs = await ReadSubscriptionsAsync(customerId, ct);
        return subs.FirstOrDefault(s => s.SubscriptionId == subscriptionId) ?? throw NotFound();
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // a genuine "no such customer"; unreadable bodies are not mapped to absence
        }
    }

    private async Task<int> EnsureCustomerAsync(SubscriberIdentity who, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(who.Reference, ct);
        if (existing is not null) return existing.Value;

        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = who.FirstName,
                        LastName = who.LastName,
                        Email = who.Email,
                        Reference = who.Reference
                    }
                }
            }, NoRetry, ct);
            if (created.Customer?.Id is int id) return id;
            throw new SubscriptionException(SubscriptionFailureKind.ProviderError, "Customer creation returned no id.");
        }
        catch (Exception ex) when (IsProviderFailure(ex))
        {
            _logger.LogWarning(ex, "Create customer {User}: write did not complete cleanly ({Status}); settling by read", who.Reference, StatusOf(ex));
            var settled = await FindCustomerIdAsync(who.Reference, ct);
            if (settled is not null) return settled.Value;
            throw;
        }
    }

    private async Task<IReadOnlyList<UserSubscription>> ReadSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return items.Select(i => i?.Subscription).Where(s => s?.Id is not null).Select(s => Map(s!)).ToList();
    }

    private static UserSubscription Map(Subscription s)
    {
        var cents = s.Product?.PriceInCents;
        return new UserSubscription(
            s.Id!.Value,
            s.Product?.Handle,
            s.Product?.Name,
            cents,
            cents / 100m,
            s.State?.Value ?? "unknown",
            s.NextAssessmentAt,
            s.CanceledAt);
    }

    private static bool IsCanceled(UserSubscription s) => s.State == "canceled";
    private static bool IsActiveOrTrialing(UserSubscription s) => s.State is "active" or "trialing";
    private static bool IsLive(UserSubscription s) => s.State is not ("canceled" or "expired" or "failed_to_create");

    private static CancellationTokenSource Budget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private async Task<IAsyncDisposable> LockAsync(string reference, CancellationToken ct)
    {
        var gate = Locks[(uint)StringComparer.Ordinal.GetHashCode(reference) % (uint)Locks.Length];
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { gate.Release(); return ValueTask.CompletedTask; }
    }

    /// <summary>The provider's own validation messages (never request data) for the typed write errors.</summary>
    private static string Detail(ApiException ex) => ex switch
    {
        ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        _ => string.Empty
    };

    private static bool IsProviderFailure(Exception ex) => ex is SdkException;

    private static int? StatusOf(Exception ex) => ex is ApiException api ? (int)api.StatusCode : null;

    /// <summary>One ladder, used by every call: SDK failures become a <see cref="SubscriptionException"/>.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionException) { throw; }
        catch (ApiException ex) // typed Case A, Case B raw, and ResponseDeserializationException all land here
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "Maxio call failed with HTTP {Status}: {Detail}", status, Detail(ex));
            // Our credentials / our quota / provider 5xx / unreadable body: none of it is the caller's fault.
            var kind = status >= 500 || status is 401 or 403 or 429
                ? SubscriptionFailureKind.ProviderUnavailable
                : SubscriptionFailureKind.ProviderError;
            throw new SubscriptionException(kind, "The billing service could not complete the request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(SubscriptionFailureKind.ProviderUnavailable, "The billing service did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(SubscriptionFailureKind.ProviderUnavailable, "The billing service is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or unusable");
            throw new SubscriptionException(SubscriptionFailureKind.ProviderError, "The billing service is misconfigured.", ex);
        }
        catch (OperationCanceledException ex)
        {
            // Our own budget elapsing (or the caller going away) is a timeout from the caller's view.
            throw new SubscriptionException(SubscriptionFailureKind.ProviderUnavailable, "The billing service did not answer in time.", ex);
        }
    }
}
