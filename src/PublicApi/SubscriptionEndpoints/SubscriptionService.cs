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

/// <summary>
/// Fronts the Maxio SDK. The shopper -> Maxio customer link is the Maxio customer "reference" (= eShop user id),
/// so no table of our own is needed. Every failure leaves here as a <see cref="SubscriptionException"/>
/// carrying a caller-safe message and an HTTP status; provider text never reaches the caller.
/// </summary>
public sealed class SubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    // Every write goes out once: the SDK must never resend it.
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    // Striped in-process locks serialise a same-instance double click (no per-user state is kept).
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _log;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> log)
    {
        _client = client;
        _settings = settings.Value;
        _users = users;
        _log = log;
    }

    // ---------------------------------------------------------------- public operations

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Linked(ct);
        var products = await GetOfferedProductsAsync(cts.Token);
        return products.Select(ToPlanDto).ToList();
    }

    public async Task<(IReadOnlyList<SubscriptionDto> Items, bool IsComplete)> ListMineAsync(string? userName, CancellationToken ct)
    {
        using var cts = Linked(ct);
        var user = await ResolveUserAsync(userName);
        var customerId = await FindCustomerIdAsync(user.Id, cts.Token);
        if (customerId is null)
            return (Array.Empty<SubscriptionDto>(), true);
        var (subs, complete) = await ListCustomerSubscriptionsAsync(customerId.Value, cts.Token);
        return (subs.Select(ToDto).ToList(), complete);
    }

    public async Task<SubscriptionDto> SubscribeAsync(string? userName, string? planHandle, CancellationToken _)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");
        // A write runs on the call budget alone so a hang-up never cuts it after the provider may have acted.
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;

        var user = await ResolveUserAsync(userName);
        using var _lock = await LockAsync("user:" + user.Id, ct);

        var offered = await GetOfferedProductsAsync(ct);
        if (!offered.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            throw new SubscriptionException(422, "That plan is not offered.");

        var customerId = await EnsureCustomerAsync(user, ct);

        var existing = await FindLiveOnPlanAsync(customerId, planHandle, ct);
        if (existing is not null)
            return ToDto(existing);

        MaxioAdvancedBilling.Models.Subscription? created = null;
        try
        {
            var response = await Call(() => _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            // The catalog plans need no card: bill by invoice (remittance) instead of automatic card collection,
                            // which the sandbox refuses without a payment profile on file.
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                        },
                    },
                }, WriteOptions, ct), write: true);
            created = response.Subscription;
        }
        catch (SubscriptionException ex) when (ex.Ambiguous || ex.Status == 422)
        {
            // Settle by reading what the shopper holds now; never send the write a second time.
            existing = await FindLiveOnPlanAsync(customerId, planHandle, ct);
            if (existing is not null)
                return ToDto(existing);
            if (ex.Ambiguous)
                throw new SubscriptionException(502, "The outcome of the subscription is unknown; check your subscriptions before retrying.", true, ex);
            throw;
        }

        if (created is null)
        {
            existing = await FindLiveOnPlanAsync(customerId, planHandle, ct);
            created = existing ?? throw new SubscriptionException(502, "The billing system returned an unreadable answer.", true);
        }
        if (created.State == SubscriptionState.Pending || created.State == SubscriptionState.Assessing)
            created = await TryReadAsync(created.Id, ct) ?? created;

        _log.LogInformation("Subscribed user {UserId} to {Plan}: subscription {SubscriptionId} state {State}",
            user.Id, planHandle, created.Id, created.State?.Value);
        return ToDto(created);
    }

    public async Task<SubscriptionDto> SwitchAsync(string? userName, int subscriptionId, string? newPlanHandle, CancellationToken _)
    {
        if (string.IsNullOrWhiteSpace(newPlanHandle))
            throw new SubscriptionException(400, "newPlanHandle is required.");
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;

        var user = await ResolveUserAsync(userName);
        using var _lock = await LockAsync("sub:" + subscriptionId, ct);

        var current = await ReadOwnedAsync(user, subscriptionId, ct);
        if (string.Equals(current.Product?.Handle, newPlanHandle, StringComparison.Ordinal) && IsLive(current))
            return ToDto(current);
        if (!IsLive(current))
            throw new SubscriptionException(409, "That subscription is not active.");

        var offered = await GetOfferedProductsAsync(ct);
        if (!offered.Any(p => string.Equals(p.Handle, newPlanHandle, StringComparison.Ordinal)))
            throw new SubscriptionException(422, "That plan is not offered.");

        try
        {
            var response = await Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = newPlanHandle },
                    },
                }, WriteOptions, ct), write: true);
            var result = response.Subscription ?? await TryReadAsync(subscriptionId, ct)
                ?? throw new SubscriptionException(502, "The billing system returned an unreadable answer.", true);
            _log.LogInformation("Switched subscription {SubscriptionId} for user {UserId} to {Plan}", subscriptionId, user.Id, newPlanHandle);
            return ToDto(result);
        }
        catch (SubscriptionException ex) when (ex.Ambiguous || ex.Status == 422)
        {
            var now = await TryReadAsync(subscriptionId, ct);
            if (now is not null && string.Equals(now.Product?.Handle, newPlanHandle, StringComparison.Ordinal))
                return ToDto(now);
            if (ex.Ambiguous)
                throw new SubscriptionException(502, "The outcome of the plan switch is unknown; check your subscriptions before retrying.", true, ex);
            throw;
        }
    }

    public async Task<SubscriptionDto> CancelAsync(string? userName, int subscriptionId, CancellationToken _)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;

        var user = await ResolveUserAsync(userName);
        using var _lock = await LockAsync("sub:" + subscriptionId, ct);

        var current = await ReadOwnedAsync(user, subscriptionId, ct);
        if (current.State == SubscriptionState.Canceled)
            return ToDto(current);

        try
        {
            var response = await Call(() => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, WriteOptions, ct), write: true);
            var result = response.Subscription ?? await TryReadAsync(subscriptionId, ct)
                ?? throw new SubscriptionException(502, "The billing system returned an unreadable answer.", true);
            _log.LogInformation("Canceled subscription {SubscriptionId} for user {UserId}", subscriptionId, user.Id);
            return ToDto(result);
        }
        catch (SubscriptionException ex) when (ex.Ambiguous || ex.Status == 422)
        {
            var now = await TryReadAsync(subscriptionId, ct);
            if (now?.State == SubscriptionState.Canceled)
                return ToDto(now);
            if (ex.Ambiguous)
                throw new SubscriptionException(502, "The outcome of the cancellation is unknown; check your subscriptions before retrying.", true, ex);
            throw;
        }
    }

    // ---------------------------------------------------------------- helpers

    private CancellationTokenSource Linked(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static async Task<IDisposable> LockAsync(string key, CancellationToken ct)
    {
        var gate = Locks[(key.GetHashCode() & int.MaxValue) % Locks.Length];
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    /// <summary>The caller identity comes from the JWT name claim only.</summary>
    private async Task<ApplicationUser> ResolveUserAsync(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new SubscriptionException(401, "Not authenticated.");
        var user = await _users.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(401, "Not authenticated.");
    }

    private async Task<List<Product>> GetOfferedProductsAsync(CancellationToken ct)
    {
        var result = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await Call(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                }, null, ct));
            result.AddRange(items.Select(i => i.Product).Where(p => p.ArchivedAt is null));
            if (items.Count < PageSize)
                return result;
        }
        // Incomplete read: never treat it as "plan not offered".
        throw new SubscriptionException(503, "The plan catalog is temporarily unavailable.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await Call(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, null, ct));
            return response.Customer.Id;
        }
        catch (SubscriptionException ex) when (ex.Status == 404)
        {
            return null; // only a 404 is absence; any other failure must not fall through to a create
        }
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(user.Id, ct);
        if (existing is not null)
            return existing.Value;

        var email = user.Email ?? user.UserName ?? user.Id;
        var local = email.Split('@')[0];
        try
        {
            var created = await Call(() => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "eShop",
                            Email = email,
                            Reference = user.Id,
                            Organization = email,
                        },
                    },
                }, WriteOptions, ct), write: true);
            if (created.Customer.Id is int id)
                return id;
        }
        catch (SubscriptionException ex) when (ex.Ambiguous || ex.Status == 422)
        {
            // fall through to the settling read
            var again = await FindCustomerIdAsync(user.Id, ct);
            if (again is not null)
                return again.Value;
            throw;
        }
        var settled = await FindCustomerIdAsync(user.Id, ct);
        return settled ?? throw new SubscriptionException(502, "The billing system returned an unreadable answer.", true);
    }

    private async Task<(List<MaxioAdvancedBilling.Models.Subscription> Items, bool Complete)> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var result = new List<MaxioAdvancedBilling.Models.Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await Call(() => _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PageSize }, null, ct));
            result.AddRange(items.Select(i => i.Subscription).Where(s => s is not null)!);
            if (items.Count < PageSize)
                return (result, true);
        }
        return (result, false);
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> FindLiveOnPlanAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var (subs, complete) = await ListCustomerSubscriptionsAsync(customerId, ct);
        var match = subs.FirstOrDefault(s => IsLive(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal));
        if (match is null && !complete)
            throw new SubscriptionException(503, "Your subscriptions are temporarily unavailable.");
        return match;
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> TryReadAsync(int? id, CancellationToken ct)
    {
        if (id is null) return null;
        try
        {
            var r = await Call(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id.Value }, null, ct));
            return r.Subscription;
        }
        catch (SubscriptionException)
        {
            return null;
        }
    }

    /// <summary>Reads a subscription and requires it to belong to the caller's Maxio customer; else 404 (no existence leak).</summary>
    private async Task<MaxioAdvancedBilling.Models.Subscription> ReadOwnedAsync(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(user.Id, ct);
        if (customerId is null)
            throw new SubscriptionException(404, "Subscription not found.");
        try
        {
            var r = await Call(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, null, ct));
            var sub = r.Subscription;
            if (sub is null || sub.Customer?.Id != customerId)
                throw new SubscriptionException(404, "Subscription not found.");
            return sub;
        }
        catch (SubscriptionException ex) when (ex.Status == 404)
        {
            throw new SubscriptionException(404, "Subscription not found.");
        }
    }

    private static bool IsLive(MaxioAdvancedBilling.Models.Subscription s) =>
        s.State is not null
        && s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate && s.State != SubscriptionState.TrialEnded;

    private static SubscriptionPlanDto ToPlanDto(Product p) => new()
    {
        Id = p.Id,
        Handle = p.Handle,
        Name = p.Name,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents is long c ? c / 100m : null,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents,
        Price = s.ProductPriceInCents is long c ? c / 100m : null,
        State = s.State?.Value,
        NextBillingAt = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    /// <summary>Single place where SDK failures become caller-safe <see cref="SubscriptionException"/>s.</summary>
    private async Task<T> Call<T>(Func<Task<T>> call, bool write = false)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex) // typed, raw, and ResponseDeserializationException all derive from it
        {
            var status = (int)ex.StatusCode;
            _log.LogWarning("Maxio {Method} {Status} ({Kind}) {Detail}", ex.Method, status, ex.GetType().Name, ErrorDetail(ex));
            if (ex is ResponseDeserializationException && status is >= 200 and < 300)
                throw new SubscriptionException(502, "The billing system returned an unreadable answer.", write, ex);
            throw status switch
            {
                404 => new SubscriptionException(404, "Not found."),
                400 or 409 or 422 => new SubscriptionException(422, "The billing system rejected the request.", false, ex),
                401 or 403 => new SubscriptionException(502, "Billing system unavailable.", false, ex),
                429 => new SubscriptionException(503, "Billing system is busy; try again shortly.", false, ex),
                _ => new SubscriptionException(502, "Billing system error.", false, ex),
            };
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(504, "The billing system did not answer in time.", write, ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio call failed to connect");
            throw new SubscriptionException(502, "The billing system is unreachable.", write, ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or not applicable");
            throw new SubscriptionException(502, "Billing system unavailable.", false, ex);
        }
        catch (OperationCanceledException ex) when (!ex.CancellationToken.IsCancellationRequested || write)
        {
            throw new SubscriptionException(504, "The billing system did not answer in time.", write, ex);
        }
    }

    private static string ErrorDetail(ApiException ex) => ex switch
    {
        ApiException<RawError> raw => TryString(() => raw.Error.ReadAsString()),
        ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var l) => string.Join("; ", l.Errors),
        ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var l) => string.Join("; ", l.Errors),
        _ => string.Empty,
    };

    private static string TryString(Func<string> f)
    {
        try { return f(); } catch { return string.Empty; }
    }
}
