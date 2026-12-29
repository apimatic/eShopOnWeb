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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionService
{
    Task<PlanList> GetPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId);
}

/// <summary>
/// Maxio is the system of record: the Maxio customer's <c>reference</c> is the eShop user id,
/// so no local storage is needed. Every SDK failure is translated here into a <see cref="SubscriptionException"/>.
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPlanPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    // Every write passes this: the SDK must never resend it.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    // Striped (no per-user state kept) in-process lock to serialise a double click for one user.
    private static readonly SemaphoreSlim[] UserLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _users;
    private readonly string _family;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> users,
        IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _users = users;
        _family = settings.Value.ProductFamilyHandle!;
        _logger = logger;
    }

    // ---------------------------------------------------------------- reads

    public async Task<PlanList> GetPlansAsync(CancellationToken requestAborted)
    {
        using var cts = Linked(requestAborted);
        try { return await LoadPlansAsync(cts.Token); }
        catch (Exception ex) when (ShouldTranslate(ex)) { throw Translate(ex, "list plans"); }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken requestAborted)
    {
        using var cts = Linked(requestAborted);
        try
        {
            var user = await ResolveUserAsync(userName);
            var customerId = await FindCustomerIdAsync(user.Id, cts.Token);
            if (customerId is null) return Array.Empty<SubscriptionDto>(); // never create on a read
            var subs = await ListFamilySubscriptionsAsync(customerId.Value, cts.Token);
            return subs.Select(ToDto).ToList();
        }
        catch (Exception ex) when (ShouldTranslate(ex)) { throw Translate(ex, "list subscriptions"); }
    }

    // ---------------------------------------------------------------- writes (run on the call budget, not the caller's abort token)

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        SemaphoreSlim? gate = null;
        try
        {
            var user = await ResolveUserAsync(userName);
            var handle = await ValidatePlanAsync(planHandle, ct);   // before any write, incl. customer creation

            gate = UserLocks[(uint)user.Id.GetHashCode() % UserLocks.Length];
            await gate.WaitAsync(ct);

            var customerId = await EnsureCustomerAsync(user, ct);

            var existing = await FindLiveAsync(customerId, handle, ct);
            if (existing is not null)
            {
                _logger.LogWarning("Subscribe repeat absorbed: user {UserId} already holds {Plan} (subscription {SubscriptionId})", user.Id, handle, existing.Id);
                return ToDto(existing);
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
                                ProductHandle = handle,
                                CustomerId = customerId,
                                // The plans do not require a card: bill by invoice (remittance) instead of card capture.
                                PaymentCollectionMethod = CollectionMethod.Remittance
                            }
                        }
                    }, requestOptions: SendOnce, cancellationToken: ct);
                var sub = created.Subscription ?? throw new SubscriptionException(502, "Billing returned an unreadable subscription.");
                _logger.LogInformation("Subscribed user {UserId} (customer {CustomerId}) to {Plan}: subscription {SubscriptionId}", user.Id, customerId, handle, sub.Id);
                return ToDto(sub);
            }
            catch (Exception ex) when (IsSettleable(ex))
            {
                var settled = await FindLiveAsync(customerId, handle, ct);
                if (settled is not null)
                {
                    _logger.LogWarning("Subscribe outcome settled by read for user {UserId}: subscription {SubscriptionId}", user.Id, settled.Id);
                    return ToDto(settled);
                }
                throw;
            }
        }
        catch (Exception ex) when (ShouldTranslate(ex)) { throw Translate(ex, "subscribe"); }
        finally { gate?.Release(); }
    }

    public async Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        try
        {
            var user = await ResolveUserAsync(userName);
            var handle = await ValidatePlanAsync(planHandle, ct);
            var customerId = await FindCustomerIdAsync(user.Id, ct) ?? throw NotFound();
            var current = await FindOwnedAsync(customerId, subscriptionId, ct);

            if (SameHandle(current.Product?.Handle, handle))
                return ToDto(current); // already on the plan: repeat absorbed
            if (!IsLive(current))
                throw new SubscriptionException(409, "This subscription is not active, so its plan cannot be changed.");

            try
            {
                var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle }
                        }
                    }, requestOptions: SendOnce, cancellationToken: ct);
                var sub = migrated.Subscription;
                if (sub is null || !SameHandle(sub.Product?.Handle, handle))
                    sub = await FindOwnedAsync(customerId, subscriptionId, ct); // confirm from the live record
                _logger.LogInformation("Switched subscription {SubscriptionId} of user {UserId} to {Plan}", subscriptionId, user.Id, handle);
                return ToDto(sub);
            }
            catch (Exception ex) when (IsSettleable(ex))
            {
                var settled = await FindOwnedAsync(customerId, subscriptionId, ct);
                if (SameHandle(settled.Product?.Handle, handle))
                {
                    _logger.LogWarning("Switch outcome settled by read for subscription {SubscriptionId}", subscriptionId);
                    return ToDto(settled);
                }
                throw;
            }
        }
        catch (Exception ex) when (ShouldTranslate(ex)) { throw Translate(ex, "switch plan"); }
    }

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        try
        {
            var user = await ResolveUserAsync(userName);
            var customerId = await FindCustomerIdAsync(user.Id, ct) ?? throw NotFound();
            var current = await FindOwnedAsync(customerId, subscriptionId, ct);
            if (!IsLive(current))
                return ToDto(current); // already canceled/ended: repeat absorbed

            try
            {
                // No body: immediate cancellation.
                var canceled = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    requestOptions: SendOnce, cancellationToken: ct);
                var sub = canceled.Subscription;
                if (sub is null || IsLive(sub))
                    sub = await FindOwnedAsync(customerId, subscriptionId, ct);
                _logger.LogInformation("Canceled subscription {SubscriptionId} of user {UserId}", subscriptionId, user.Id);
                return ToDto(sub);
            }
            catch (Exception ex) when (IsSettleable(ex))
            {
                var settled = await FindOwnedAsync(customerId, subscriptionId, ct);
                if (!IsLive(settled))
                {
                    _logger.LogWarning("Cancel outcome settled by read for subscription {SubscriptionId}", subscriptionId);
                    return ToDto(settled);
                }
                throw;
            }
        }
        catch (Exception ex) when (ShouldTranslate(ex)) { throw Translate(ex, "cancel"); }
    }

    // ---------------------------------------------------------------- helpers

    private static CancellationTokenSource Linked(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    private async Task<ApplicationUser> ResolveUserAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        if (user is null) throw new SubscriptionException(401, "Unknown user.");
        return user;
    }

    /// <summary>Walks the plan pages; Truncated says the page ceiling stopped the walk.</summary>
    private async Task<PlanList> LoadPlansAsync(CancellationToken ct)
    {
        var result = new PlanList();
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { result.Truncated = true; break; }
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + _family, Page = page, PerPage = PerPage },
                cancellationToken: ct);
            foreach (var p in items.Select(i => i.Product))
            {
                if (p is null || p.ArchivedAt is not null || string.IsNullOrEmpty(p.Handle)) continue;
                result.Plans.Add(new PlanDto
                {
                    Handle = p.Handle!,
                    Name = p.Name,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value
                });
            }
            if (items.Count < PerPage) break;
        }
        return result;
    }

    /// <summary>The handle must be one of the plans this app offers (configured family), checked before any write.</summary>
    private async Task<string> ValidatePlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");
        var plans = await LoadPlansAsync(ct);
        var match = plans.Plans.FirstOrDefault(p => SameHandle(p.Handle, planHandle.Trim()));
        if (match is not null) return match.Handle;
        if (plans.Truncated)
            throw new SubscriptionException(503, "The plan catalog could not be fully read; please retry.");
        throw new SubscriptionException(400, $"Unknown plan '{planHandle}'.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer?.Id ?? throw new SubscriptionException(502, "Billing returned an unreadable customer.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var found = await FindCustomerIdAsync(user.Id, ct);
        if (found is not null) return found.Value;

        if (string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionException(400, "The account has no email address, which billing requires.");
        var email = user.Email!;
        var local = email.Split('@')[0];

        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                        LastName = "Shopper",
                        Email = email,
                        Reference = user.Id
                    }
                }
            }, requestOptions: SendOnce, cancellationToken: ct);
            var id = created.Customer?.Id ?? throw new SubscriptionException(502, "Billing returned an unreadable customer.");
            _logger.LogInformation("Created Maxio customer {CustomerId} for user {UserId}", id, user.Id);
            return id;
        }
        catch (Exception ex) when (IsSettleable(ex))
        {
            var settled = await FindCustomerIdAsync(user.Id, ct);
            if (settled is not null) return settled.Value;
            throw;
        }
    }

    /// <summary>The customer's subscriptions limited to the configured product family.</summary>
    private async Task<List<Subscription>> ListFamilySubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var all = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return all.Select(s => s.Subscription)
            .Where(s => s is not null && s.Id is not null && SameHandle(s.Product?.ProductFamily?.Handle, _family))
            .Select(s => s!)
            .ToList();
    }

    private async Task<Subscription?> FindLiveAsync(int customerId, string planHandle, CancellationToken ct) =>
        (await ListFamilySubscriptionsAsync(customerId, ct)).FirstOrDefault(s => IsLive(s) && SameHandle(s.Product?.Handle, planHandle));

    /// <summary>Ownership check: the id must be one of the caller's customer's subscriptions in this family, else 404.</summary>
    private async Task<Subscription> FindOwnedAsync(int customerId, int subscriptionId, CancellationToken ct) =>
        (await ListFamilySubscriptionsAsync(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId) ?? throw NotFound();

    private static SubscriptionException NotFound() => new(404, "Subscription not found.");

    private static bool SameHandle(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsLive(Subscription s) =>
        s.State is null || !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate);

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt
    };

    // ---------------------------------------------------------------- error boundary

    private static bool IsSettleable(Exception ex) => ex is ApiException or SdkConnectionException;

    private static bool ShouldTranslate(Exception ex) => ex is not SubscriptionException;

    private static string? Detail(Exception ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null,
        ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null,
        _ => null
    };

    /// <summary>One ladder for every SDK failure kind; never leaks SDK messages to the caller.</summary>
    private SubscriptionException Translate(Exception ex, string what)
    {
        switch (ex)
        {
            case OperationCanceledException:
                _logger.LogError(ex, "Billing call budget exceeded during {Operation}", what);
                return new SubscriptionException(504, $"Billing did not finish in time ({what}); the outcome may be unknown, please check your subscriptions.", ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Billing timed out during {Operation}", what);
                return new SubscriptionException(504, $"Billing did not answer in time ({what}); the outcome may be unknown, please check your subscriptions.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                _logger.LogError(ex, "Billing returned {Status} during {Operation}: {Detail}", status, what, Detail(ex));
                if (status == 422)
                    return new SubscriptionException(422, Detail(ex) is { Length: > 0 } d ? $"Billing refused the request: {d}" : "Billing refused the request.", ex);
                if (status >= 200 && status < 300)
                    return new SubscriptionException(502, "Billing returned a response that could not be processed; the outcome may be unknown.", ex);
                if (status == 429)
                    return new SubscriptionException(503, "Billing is temporarily unavailable.", ex);
                return new SubscriptionException(502, "Billing is unavailable.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Billing unreachable during {Operation}", what);
                return new SubscriptionException(502, "Billing is unreachable; the outcome may be unknown, please check your subscriptions.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Billing credentials rejected or missing during {Operation}", what);
                return new SubscriptionException(502, "Billing is unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure during {Operation}", what);
                return new SubscriptionException(500, "Unexpected error.", ex);
        }
    }
}
