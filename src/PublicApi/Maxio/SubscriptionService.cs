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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing on top of Maxio Advanced Billing. State is never stored locally: every answer is built
/// from a live Maxio read, and the Maxio customer is keyed by the eShopOnWeb user id (customer reference).
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(45);

    // Every write is sent exactly once by the SDK; the app settles unknown outcomes by reading.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    // Subscription states that mean "the user still holds this subscription".
    private static readonly HashSet<string> NotLiveStates = new()
    {
        SubscriptionState.Canceled.Value, SubscriptionState.Expired.Value, SubscriptionState.FailedToCreate.Value,
        SubscriptionState.TrialEnded.Value, SubscriptionState.Suspended.Value,
    };

    // In-process serialisation per user (striped) so a double-click yields one customer and one subscription.
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> users,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct)
    {
        using var cts = ReadScope(ct);
        var products = await Guard(() => LoadFamilyProducts(false, cts.Token));
        return products.Select(ToPlan).ToList();
    }

    private async Task<List<Product>> LoadFamilyProducts(bool includeArchived, CancellationToken ct)
    {
        var items = await ReadAllPages(async page => await _client.ProductFamilies.ListProductsForProductFamily(
            new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PerPage,
                IncludeArchived = includeArchived ? true : null,
            }, cancellationToken: ct));
        return items.Select(i => i.Product).Where(p => !string.IsNullOrEmpty(p.Handle))
            .Where(p => includeArchived || p.ArchivedAt is null).ToList();
    }

    private static PlanDto ToPlan(Product p) =>
        new(p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value);

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string? userName, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "planHandle is required.");
        var identity = await ResolveIdentity(userName);

        using var gate = await Lock(identity.Reference, ct);
        using var cts = ReadScope(ct);
        // Invariant: only plans of the configured family that the app offers.
        var plans = await Guard(() => LoadFamilyProducts(false, cts.Token));
        if (!plans.Any(p => p.Handle == planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, $"Unknown subscription plan '{planHandle}'.");

        var customerId = await EnsureCustomer(identity, cts.Token);

        var existing = await Guard(() => FindLiveOnPlan(customerId, planHandle!, cts.Token));
        if (existing is not null)
            return existing;

        using var write = WriteScope();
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
                        // No card capture: bill by invoice (remittance) so no payment method is needed at signup.
                        PaymentCollectionMethod = CollectionMethod.Remittance,
                    },
                },
            }, SendOnce, write.Token);
            var dto = ToDto(created.Subscription);
            _logger.LogInformation("Subscribed customer {CustomerId} to {Plan}: subscription {SubscriptionId} state {State}",
                customerId, planHandle, dto.SubscriptionId, dto.State);
            return dto;
        }
        catch (Exception ex) when (IsSettleable(ex))
        {
            // Refused or dropped: the user may still hold what they asked for.
            var settled = await TrySettle(() => FindLiveOnPlan(customerId, planHandle!, CancellationToken.None));
            if (settled is not null)
            {
                _logger.LogWarning(ex, "CreateSubscription outcome settled by read for customer {CustomerId}", customerId);
                return settled;
            }
            throw Translate(ex, SubscriptionErrors.Of(ex));
        }
    }

    // ----------------------------------------------------------------- list

    public async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string? userName, CancellationToken ct)
    {
        var identity = await ResolveIdentity(userName);
        using var cts = ReadScope(ct);
        return await Guard(async () =>
        {
            var customerId = await FindCustomerId(identity.Reference, cts.Token);
            if (customerId is null)
                return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await LoadFamilySubscriptions(customerId.Value, cts.Token);
            return subs.Select(ToDto).OrderBy(s => s.SubscriptionId).ToList();
        });
    }

    // --------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(string? userName, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "planHandle is required.");
        var identity = await ResolveIdentity(userName);

        using var gate = await Lock(identity.Reference, ct);
        using var cts = ReadScope(ct);
        var plans = await Guard(() => LoadFamilyProducts(false, cts.Token));
        if (!plans.Any(p => p.Handle == planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, $"Unknown subscription plan '{planHandle}'.");

        var sub = await Owned(identity, subscriptionId, cts.Token);
        if (!IsLive(sub))
            throw new SubscriptionException(HttpStatusCode.Conflict, "Subscription is not active and cannot be switched.");
        if (sub.Product?.Handle == planHandle)
            return ToDto(sub);

        using var write = WriteScope();
        try
        {
            var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = subscriptionId,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                },
            }, SendOnce, write.Token);
            var dto = ToDto(migrated.Subscription);
            _logger.LogInformation("Subscription {SubscriptionId} switched to {Plan}", subscriptionId, planHandle);
            return dto;
        }
        catch (Exception ex) when (IsSettleable(ex))
        {
            var settled = await TrySettle(async () =>
            {
                var again = (await _client.Subscriptions.ReadSubscription(
                    new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: CancellationToken.None)).Subscription;
                return again?.Product?.Handle == planHandle ? ToDto(again) : null;
            });
            if (settled is not null)
            {
                _logger.LogWarning(ex, "MigrateSubscriptionProduct outcome settled by read for {SubscriptionId}", subscriptionId);
                return settled;
            }
            throw Translate(ex, SubscriptionErrors.Of(ex));
        }
    }

    // --------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(string? userName, int subscriptionId, CancellationToken ct)
    {
        var identity = await ResolveIdentity(userName);

        using var gate = await Lock(identity.Reference, ct);
        using var cts = ReadScope(ct);
        var sub = await Owned(identity, subscriptionId, cts.Token);
        if (!IsLive(sub))
            return ToDto(sub); // already no longer active: same success

        using var write = WriteScope();
        try
        {
            var canceled = await _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, write.Token);
            _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
            return ToDto(canceled.Subscription);
        }
        catch (Exception ex) when (IsSettleable(ex))
        {
            var settled = await TrySettle(async () =>
            {
                var again = (await _client.Subscriptions.ReadSubscription(
                    new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: CancellationToken.None)).Subscription;
                return again is not null && !IsLive(again) ? ToDto(again) : null;
            });
            if (settled is not null)
            {
                _logger.LogWarning(ex, "CancelSubscription outcome settled by read for {SubscriptionId}", subscriptionId);
                return settled;
            }
            throw Translate(ex, null);
        }
    }

    // -------------------------------------------------------------- helpers

    private record Identity(string Reference, string Email, string FirstName, string LastName);

    private async Task<Identity> ResolveIdentity(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new SubscriptionException(HttpStatusCode.Unauthorized, "Unauthenticated.");
        var user = await _users.FindByNameAsync(userName);
        if (user is null)
            throw new SubscriptionException(HttpStatusCode.Unauthorized, "Unknown user.");
        var email = string.IsNullOrWhiteSpace(user.Email) ? userName : user.Email;
        var local = email.Split('@')[0];
        return new Identity(user.Id, email, string.IsNullOrWhiteSpace(local) ? "Shopper" : local, "Shopper");
    }

    private async Task<IDisposable> Lock(string reference, CancellationToken ct)
    {
        var sem = Locks[(uint)reference.GetHashCode() % Locks.Length];
        await sem.WaitAsync(ct);
        return new Releaser(sem);
    }

    private sealed class Releaser : IDisposable
    {
        private SemaphoreSlim? _s;
        public Releaser(SemaphoreSlim s) => _s = s;
        public void Dispose() => Interlocked.Exchange(ref _s, null)?.Release();
    }

    private static CancellationTokenSource ReadScope(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ReadBudget);
        return cts;
    }

    // A write runs on its own budget, not the caller's abort token, so a hang-up never cuts it mid-flight.
    private static CancellationTokenSource WriteScope() => new(WriteBudget);

    private async Task<int?> FindCustomerId(string reference, CancellationToken ct)
    {
        try
        {
            var c = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return c.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(Identity id, CancellationToken ct)
    {
        var existing = await Guard(() => FindCustomerId(id.Reference, ct));
        if (existing is not null)
            return existing.Value;

        using var write = WriteScope();
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = id.FirstName,
                        LastName = id.LastName,
                        Email = id.Email,
                        Reference = id.Reference,
                    },
                },
            }, SendOnce, write.Token);
            return created.Customer.Id
                ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider returned no customer id.");
        }
        catch (Exception ex) when (IsSettleable(ex))
        {
            var settled = await TrySettle(async () => await FindCustomerId(id.Reference, CancellationToken.None));
            if (settled is not null)
                return settled.Value;
            throw Translate(ex, null);
        }
    }

    private async Task<List<Subscription>> LoadCustomerSubscriptions(int customerId, CancellationToken ct)
    {
        var items = await ReadAllPages(async page => await _client.Subscriptions.ListSubscriptions(
            new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PerPage }, cancellationToken: ct));
        return items.Select(i => i.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<List<Subscription>> LoadFamilySubscriptions(int customerId, CancellationToken ct)
    {
        var handles = (await LoadFamilyProducts(true, ct)).Select(p => p.Handle!).ToHashSet();
        var subs = await LoadCustomerSubscriptions(customerId, ct);
        return subs.Where(s => s.Product?.Handle is { } h && handles.Contains(h)).ToList();
    }

    private async Task<SubscriptionDto?> FindLiveOnPlan(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await LoadCustomerSubscriptions(customerId, ct);
        var match = subs.Where(s => IsLive(s) && s.Product?.Handle == planHandle).OrderBy(s => s.Id).FirstOrDefault();
        return match is null ? null : ToDto(match);
    }

    /// <summary>Ownership check: the id must be one of the caller's own subscriptions in the configured family.</summary>
    private async Task<Subscription> Owned(Identity identity, int subscriptionId, CancellationToken ct)
    {
        var sub = await Guard(async () =>
        {
            var customerId = await FindCustomerId(identity.Reference, ct);
            if (customerId is null) return null;
            var subs = await LoadFamilySubscriptions(customerId.Value, ct);
            return subs.FirstOrDefault(s => s.Id == subscriptionId);
        });
        return sub ?? throw new SubscriptionException(HttpStatusCode.NotFound, "Subscription not found.");
    }

    private static bool IsLive(Subscription s) => s.State is { } st && !NotLiveStates.Contains(st.Value);

    private static SubscriptionDto ToDto(Subscription? s)
    {
        if (s is null)
            throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider returned an empty subscription.");
        return new SubscriptionDto(
            s.Id ?? 0,
            s.State?.Value ?? "unknown",
            s.Product?.Handle,
            s.Product?.Name,
            (s.ProductPriceInCents ?? s.Product?.PriceInCents) is { } cents ? cents / 100m : null,
            s.NextAssessmentAt,
            s.CanceledAt);
    }

    private static async Task<List<T>> ReadAllPages<T>(Func<int, Task<IReadOnlyList<T>>> fetch)
    {
        var all = new List<T>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await fetch(page);
            all.AddRange(items);
            if (items.Count < PerPage)
                return all;
        }
        // Never hand back a silently truncated list.
        throw new SubscriptionException(HttpStatusCode.BadGateway, "Result too large to read completely.");
    }

    // ---------------------------------------------------------- error model

    private static bool IsSettleable(Exception ex) =>
        ex is ApiException or SdkConnectionException or SdkTimeoutException;

    private async Task<T?> TrySettle<T>(Func<Task<T?>> read) where T : class
    {
        try { return await read(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Settle read failed"); return null; }
    }

    private async Task<T?> TrySettle<T>(Func<Task<T?>> read, int _ = 0) where T : struct
    {
        try { return await read(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Settle read failed"); return null; }
    }

    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (SubscriptionException) { throw; }
        catch (Exception ex) when (ex is SdkException) { throw Translate(ex, null); }
    }

    private SubscriptionException Translate(Exception ex, string? detail)
    {
        switch (ex)
        {
            case SubscriptionException se:
                return se;
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new SubscriptionException(HttpStatusCode.GatewayTimeout, "Billing provider did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or rejected");
                return new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unavailable.", ex);
            case ApiException api:
                _logger.LogWarning(ex, "Maxio answered {Status}", (int)api.StatusCode);
                var code = (int)api.StatusCode;
                if (ex is ResponseDeserializationException || code is 401 or 403 or >= 500)
                    return new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unavailable.", ex);
                if (code == 429)
                    return new SubscriptionException(HttpStatusCode.ServiceUnavailable, "Temporarily unavailable.", ex);
                if (code == 404)
                    return new SubscriptionException(HttpStatusCode.NotFound, "Not found.", ex);
                return new SubscriptionException(HttpStatusCode.UnprocessableEntity,
                    detail ?? "The billing provider rejected the request.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure talking to Maxio");
                return new SubscriptionException(HttpStatusCode.InternalServerError, "Unexpected error.", ex);
        }
    }
}

internal static class SubscriptionErrors
{
    /// <summary>Provider's own 422 message list, when the typed body carries one.</summary>
    public static string? Of(Exception ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> c:
                return c.Error.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors) : null;
            case ApiException<MigrateSubscriptionProductError> m:
                return m.Error.TryGetErrorListResponseModel(out var l2) ? string.Join("; ", l2.Errors) : null;
            default:
                return null;
        }
    }
}
