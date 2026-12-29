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
/// Subscription billing on Maxio Advanced Billing (system of record). No local persistence:
/// the user-to-customer link is the Maxio customer <c>reference</c> (the eShop user id) and
/// "what does this user hold" is always read live from Maxio.
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(45);
    private const int PlanPerPage = 100;
    private const int MaxPlanPages = 10;

    // Writes are never resent by the SDK (it resends POST on 503, DELETE on anything retryable).
    // Recovery is ours: a live read settles every write (see Settle* below).
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    // Per-user in-process serialisation (striped, so nothing accumulates per user).
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _familyHandle;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _familyHandle = settings.Value.ProductFamilyHandle!.Trim();
        _logger = logger;
    }

    // ---------------------------------------------------------------- reads

    public async Task<PlanListResult> ListPlansAsync(CancellationToken ct)
    {
        using var cts = ReadScope(ct);
        var (products, complete) = await GuardAsync(() => LoadOfferedProductsAsync(cts.Token), "list plans");
        return new PlanListResult(products.Select(ToPlanDto).ToList(), complete);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(SubscriberIdentity who, CancellationToken ct)
    {
        using var cts = ReadScope(ct);
        var customerId = await GuardAsync(() => FindCustomerIdAsync(who.Reference, cts.Token), "read customer");
        if (customerId is null)
            return Array.Empty<SubscriptionDto>();
        var subs = await GuardAsync(() => ListFamilySubscriptionsAsync(customerId.Value, cts.Token), "list subscriptions");
        return subs.Select(ToDto).ToList();
    }

    // ---------------------------------------------------------------- writes

    public async Task<SubscriptionDto> SubscribeAsync(SubscriberIdentity who, string planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailure.Invalid, "A plan handle is required.");
        planHandle = planHandle.Trim();

        // Writes run on the call budget, never on the caller's abort token: a hang-up must not cut a write
        // the provider may be carrying out.
        using var cts = new CancellationTokenSource(WriteBudget);
        var ct = cts.Token;
        await using var _ = await LockAsync(who.Reference, ct);

        // Invariant: only plans the configured family offers (the application reads the set every time).
        var (offered, complete) = await GuardAsync(() => LoadOfferedProductsAsync(ct), "list plans");
        if (offered.All(p => !Same(p.Handle, planHandle)))
        {
            if (!complete)
                throw new SubscriptionException(SubscriptionFailure.Unavailable, "The plan catalog could not be read completely; try again.");
            throw new SubscriptionException(SubscriptionFailure.PlanNotOffered, "That plan is not offered.");
        }

        var customerId = await EnsureCustomerAsync(who, ct);

        // REPEATS: the user may already hold this plan (double click, caller retry) -> that is the success.
        var existing = FindLiveOnPlan(await GuardAsync(() => ListFamilySubscriptionsAsync(customerId, ct), "list subscriptions"), planHandle);
        if (existing is not null)
            return RequireActive(existing);

        Subscription created;
        try
        {
            var response = await GuardAsync(() => _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            // No card capture in this flow: the customer is invoiced and pays the invoice (remittance).
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                        },
                    },
                }, NoRetry, ct), "create subscription");
            created = response.Subscription
                ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider returned an incomplete response.");
        }
        catch (SubscriptionException ex) when (ex.Failure != SubscriptionFailure.Invalid)
        {
            // Refused, dropped or unreadable: settle against what Maxio holds now.
            var settled = await TrySettleAsync(() => ListFamilySubscriptionsAsync(customerId, ct));
            var live = settled is null ? null : FindLiveOnPlan(settled, planHandle);
            if (live is null)
                throw;
            _logger.LogWarning("Subscribe settled by read after a failed write: subscription {SubscriptionId}", live.Id);
            return RequireActive(live);
        }

        _logger.LogInformation("Subscribed customer {CustomerId} to {Plan}: subscription {SubscriptionId}", customerId, planHandle, created.Id);
        return RequireActive(created);
    }

    public async Task<SubscriptionDto> SwitchAsync(SubscriberIdentity who, int subscriptionId, string newPlanHandle)
    {
        if (string.IsNullOrWhiteSpace(newPlanHandle))
            throw new SubscriptionException(SubscriptionFailure.Invalid, "A plan handle is required.");
        newPlanHandle = newPlanHandle.Trim();

        using var cts = new CancellationTokenSource(WriteBudget);
        var ct = cts.Token;
        await using var _ = await LockAsync(who.Reference, ct);

        var (customerId, owned) = await LoadOwnedAsync(who, subscriptionId, ct);

        var (offered, complete) = await GuardAsync(() => LoadOfferedProductsAsync(ct), "list plans");
        if (offered.All(p => !Same(p.Handle, newPlanHandle)))
        {
            if (!complete)
                throw new SubscriptionException(SubscriptionFailure.Unavailable, "The plan catalog could not be read completely; try again.");
            throw new SubscriptionException(SubscriptionFailure.PlanNotOffered, "That plan is not offered.");
        }

        if (Same(owned.Product?.Handle, newPlanHandle) && IsLive(owned))
            return ToDto(owned); // already there: success without a write

        if (owned.State != SubscriptionState.Active && owned.State != SubscriptionState.Trialing)
            throw new SubscriptionException(SubscriptionFailure.Conflict, "Only an active subscription can switch plans.");

        try
        {
            var response = await GuardAsync(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = newPlanHandle },
                    },
                }, NoRetry, ct), "switch plan");
            var sub = response.Subscription
                ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider returned an incomplete response.");
            _logger.LogInformation("Subscription {SubscriptionId} switched to {Plan}", subscriptionId, newPlanHandle);
            return ToDto(sub);
        }
        catch (SubscriptionException ex) when (ex.Failure != SubscriptionFailure.Invalid)
        {
            var settled = await TrySettleAsync(() => ListFamilySubscriptionsAsync(customerId, ct));
            var now = settled?.FirstOrDefault(s => s.Id == subscriptionId);
            if (now is not null && Same(now.Product?.Handle, newPlanHandle) && IsLive(now))
            {
                _logger.LogWarning("Switch of {SubscriptionId} settled by read after a failed write", subscriptionId);
                return ToDto(now);
            }
            throw;
        }
    }

    public async Task<SubscriptionDto> CancelAsync(SubscriberIdentity who, int subscriptionId)
    {
        using var cts = new CancellationTokenSource(WriteBudget);
        var ct = cts.Token;
        await using var _ = await LockAsync(who.Reference, ct);

        var (customerId, owned) = await LoadOwnedAsync(who, subscriptionId, ct);
        if (owned.State == SubscriptionState.Canceled)
            return ToDto(owned); // already canceled: success without a write

        try
        {
            var response = await GuardAsync(() => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, ct), "cancel subscription");
            var sub = response.Subscription
                ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider returned an incomplete response.");
            _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
            return ToDto(sub);
        }
        catch (SubscriptionException ex) when (ex.Failure != SubscriptionFailure.Invalid)
        {
            var settled = await TrySettleAsync(() => ListFamilySubscriptionsAsync(customerId, ct));
            var now = settled?.FirstOrDefault(s => s.Id == subscriptionId);
            if (now is not null && now.State == SubscriptionState.Canceled)
            {
                _logger.LogWarning("Cancel of {SubscriptionId} settled by read after a failed write", subscriptionId);
                return ToDto(now);
            }
            throw;
        }
    }

    // ---------------------------------------------------------------- helpers

    private async Task<(int CustomerId, Subscription Owned)> LoadOwnedAsync(SubscriberIdentity who, int subscriptionId, CancellationToken ct)
    {
        var customerId = await GuardAsync(() => FindCustomerIdAsync(who.Reference, ct), "read customer");
        if (customerId is null)
            throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
        var subs = await GuardAsync(() => ListFamilySubscriptionsAsync(customerId.Value, ct), "list subscriptions");
        // Invariant: the id must be one of the caller's own subscriptions in the configured family.
        var owned = subs.FirstOrDefault(s => s.Id == subscriptionId)
            ?? throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
        return (customerId.Value, owned);
    }

    /// <summary>Customer lookup by reference first; create only when absent; re-read after a refused/dropped create.</summary>
    private async Task<int> EnsureCustomerAsync(SubscriberIdentity who, CancellationToken ct)
    {
        var found = await GuardAsync(() => FindCustomerIdAsync(who.Reference, ct), "read customer");
        if (found is not null)
            return found.Value;

        try
        {
            var created = await GuardAsync(() => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = who.FirstName,
                            LastName = who.LastName,
                            Email = who.Email,
                            Reference = who.Reference,
                        },
                    },
                }, NoRetry, ct), "create customer");
            return created.Customer.Id
                ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider returned an incomplete response.");
        }
        catch (SubscriptionException ex) when (ex.Failure != SubscriptionFailure.Invalid)
        {
            var again = await TrySettleAsync(() => FindCustomerIdAsync(who.Reference, ct));
            if (again is not null)
            {
                _logger.LogWarning("Customer create settled by read after a failed write");
                return again.Value;
            }
            throw;
        }
    }

    /// <summary>Maxio answers a missing reference with a raw 404 (Case B): that is the only "absent" signal.</summary>
    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListFamilySubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var all = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return all
            .Select(r => r.Subscription)
            .Where(s => s is not null && s.Product is not null
                        && Same(s.Product.ProductFamily?.Handle, _familyHandle))
            .Select(s => s!)
            .ToList();
    }

    /// <summary>Plans of the configured family (archived excluded). Stops at an empty page; IsComplete=false if the page ceiling cut it.</summary>
    private async Task<(IReadOnlyList<Product> Products, bool Complete)> LoadOfferedProductsAsync(CancellationToken ct)
    {
        var result = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _familyHandle,
                    Page = page,
                    PerPage = PlanPerPage,
                }, cancellationToken: ct);
            if (batch.Count == 0)
                return (result, true);
            result.AddRange(batch.Select(b => b.Product).Where(p => p.Handle is not null && p.ArchivedAt is null));
            if (batch.Count < PlanPerPage)
                return (result, true);
        }
        return (result, false);
    }

    private async Task<T?> TrySettleAsync<T>(Func<Task<T>> read)
    {
        try { return await GuardAsync(read, "settle by read"); }
        catch (SubscriptionException) { return default; }
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.FailedToCreate;

    private static Subscription? FindLiveOnPlan(IEnumerable<Subscription> subs, string planHandle) =>
        subs.FirstOrDefault(s => IsLive(s) && Same(s.Product?.Handle, planHandle));

    private SubscriptionDto RequireActive(Subscription s)
    {
        if (s.State != SubscriptionState.Active)
        {
            _logger.LogWarning("Subscription {SubscriptionId} is in state {State}, not active", s.Id, s.State?.Value);
            throw new SubscriptionException(SubscriptionFailure.Conflict, $"The subscription is {s.State?.Value ?? "in an unknown state"}, not active.");
        }
        return ToDto(s);
    }

    private static SubscriptionPlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle ?? "",
        Name = p.Name ?? "",
        PriceInCents = p.PriceInCents ?? 0,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle ?? "",
        PlanName = s.Product?.Name ?? "",
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        Price = (s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0) / 100m,
        State = s.State?.Value ?? "",
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    private CancellationTokenSource ReadScope(CancellationToken callerToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(ReadBudget);
        return cts;
    }

    private async Task<IAsyncDisposable> LockAsync(string reference, CancellationToken ct)
    {
        var sem = _locks[(uint)reference.GetHashCode() % (uint)_locks.Length];
        try { await sem.WaitAsync(ct); }
        catch (OperationCanceledException)
        {
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The service is busy; try again.");
        }
        return new Releaser(sem);
    }

    private sealed class Releaser : IAsyncDisposable
    {
        private SemaphoreSlim? _sem;
        public Releaser(SemaphoreSlim sem) => _sem = sem;
        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _sem, null)?.Release();
            return default;
        }
    }

    /// <summary>The one boundary translating SDK failures into <see cref="SubscriptionException"/>.</summary>
    private async Task<T> GuardAsync<T>(Func<Task<T>> call, string what)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: outcome unknown. Non-2xx: provider rejected, detail lost.
            _logger.LogWarning(ex, "Maxio {Operation}: unreadable body (HTTP {Status})", what, (int)ex.StatusCode);
            throw Provider(ex.StatusCode, ex);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio {Operation} answered HTTP {Status}: {Body}", what, (int)ex.StatusCode, Truncate(SafeRead(ex.Error)));
            throw Provider(ex.StatusCode, ex);
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
        {
            _logger.LogWarning("Maxio {Operation} answered HTTP {Status}: {Errors}", what, (int)ex.StatusCode,
                ex.Error.Match(onErrorListResponseModel: m => string.Join("; ", m.Errors), otherwise: r => Truncate(SafeRead(r))));
            throw Provider(ex.StatusCode, ex);
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> ex)
        {
            _logger.LogWarning("Maxio {Operation} answered HTTP {Status}: {Errors}", what, (int)ex.StatusCode,
                ex.Error.Match(onErrorListResponseModel: m => string.Join("; ", m.Errors), otherwise: r => Truncate(SafeRead(r))));
            throw Provider(ex.StatusCode, ex);
        }
        catch (ApiException ex) // typed {Operation}Error bodies: the status is what the boundary needs
        {
            _logger.LogWarning("Maxio {Operation} answered HTTP {Status}", what, (int)ex.StatusCode);
            throw Provider(ex.StatusCode, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("Maxio {Operation} timed out ({Timeout})", what, ex.Timeout);
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider did not answer in time.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation}: provider unreachable", what);
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider is unreachable.", null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applicable");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider is not available.", null, ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The request was cancelled or exceeded its time budget.", null, ex);
        }
    }

    /// <summary>Provider status -> failure kind. Our credentials/quota (401/403/429) are never the caller's fault.</summary>
    private static SubscriptionException Provider(HttpStatusCode status, Exception inner)
    {
        var code = (int)status;
        return code switch
        {
            401 or 403 or 429 => new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider is not available.", status, inner),
            404 => new SubscriptionException(SubscriptionFailure.NotFound, "Not found.", status, inner),
            409 or 422 => new SubscriptionException(SubscriptionFailure.Conflict, "The billing provider refused the request.", status, inner),
            >= 400 and < 500 => new SubscriptionException(SubscriptionFailure.Invalid, "The billing provider rejected the request.", status, inner),
            _ => new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider failed.", status, inner),
        };
    }

    private static string SafeRead(RawError e)
    {
        try { return e.ReadAsString(); } catch { return "<unreadable>"; }
    }

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300] + "...";
}
