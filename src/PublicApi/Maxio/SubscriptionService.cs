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

public sealed record PlanDto(string Handle, string? Name, string? Description, long? PriceInCents, int? Interval, string? IntervalUnit);
public sealed record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public sealed record SubscriptionDto(int SubscriptionId, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? State, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt);
public sealed record SubscribeResult(SubscriptionDto Subscription, bool Created);

public interface ISubscriptionService
{
    Task<PlanListDto> ListPlansAsync(CancellationToken ct);
    Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}

public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(45);

    // Fixed set of locks hashed from the user id: memory stays flat however many users come.
    private static readonly SemaphoreSlim[] UserLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> users,
        IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _users = users;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---- Card 1: plans -------------------------------------------------------------------

    public async Task<PlanListDto> ListPlansAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ReadBudget);
        try
        {
            var (plans, truncated) = await OfferedPlansAsync(cts.Token);
            return new PlanListDto(plans.Select(ToPlan).ToList(), truncated);
        }
        catch (SdkException ex) { throw Translate(ex, "list plans"); }
    }

    private async Task<(List<Product> Plans, bool Truncated)> OfferedPlansAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);

            all.AddRange(items.Select(i => i.Product).Where(p => p is { Handle: not null, ArchivedAt: null })!);
            if (items.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    // ---- Card 2: subscribe ---------------------------------------------------------------

    public async Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");

        using var cts = new CancellationTokenSource(WriteBudget);   // a write is not cut by the caller hanging up
        var token = cts.Token;
        try
        {
            var user = await GetUserAsync(userName);
            await RequireOfferedAsync(planHandle, token);

            using var _ = await LockAsync(user.Id, token);
            var customerId = await EnsureCustomerAsync(user, token);

            var existing = await FindLiveAsync(customerId, planHandle, token);
            if (existing is not null)
                return new SubscribeResult(ToDto(existing), false);

            SubscriptionResponse created;
            try
            {
                created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            // No card is captured here; Maxio refuses a paid plan with no payment method
                            // unless the subscription is invoiced (remittance) instead of auto-charged.
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                        },
                    },
                }, NoRetry, token);
            }
            catch (Exception ex) when (IsAmbiguousWrite(ex))
            {
                // The write may have landed: what the user holds now decides.
                var landed = await FindLiveAsync(customerId, planHandle, CancellationToken.None);
                if (landed is not null) return new SubscribeResult(ToDto(landed), true);
                throw new SubscriptionException(502, "The billing provider did not confirm the subscription.", ex);
            }

            var sub = created.Subscription;
            if (sub?.Id is not int id)
                throw new SubscriptionException(502, "The billing provider returned an unreadable subscription.");
            _logger.LogInformation("Subscription {SubscriptionId} created", id);

            // Confirm plan/price/state/next billing date; fall back to the write's own answer.
            try { sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: token)).Subscription ?? sub; }
            catch (SdkException ex) { _logger.LogWarning(ex, "Confirm read of subscription {SubscriptionId} failed; answering from create response", id); }
            return new SubscribeResult(ToDto(sub), true);
        }
        catch (SdkException ex) { throw Translate(ex, "subscribe"); }
    }

    // ---- Card 3: my subscriptions --------------------------------------------------------

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ReadBudget);
        try
        {
            var user = await GetUserAsync(userName);
            var customerId = await FindCustomerIdAsync(user.Id, cts.Token);
            if (customerId is null) return Array.Empty<SubscriptionDto>();
            var subs = await ListHeldAsync(customerId.Value, cts.Token);
            return subs.Select(ToDto).ToList();
        }
        catch (SdkException ex) { throw Translate(ex, "list subscriptions"); }
    }

    // ---- Card 4: switch ------------------------------------------------------------------

    public async Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");

        using var cts = new CancellationTokenSource(WriteBudget);
        var token = cts.Token;
        try
        {
            var user = await GetUserAsync(userName);
            await RequireOfferedAsync(planHandle, token);

            using var _ = await LockAsync(user.Id, token);
            var current = await LoadOwnedAsync(user.Id, subscriptionId, token);

            if (IsEnded(current.State))
                throw new SubscriptionException(409, "That subscription is no longer active and cannot be switched.");
            if (string.Equals(current.Product?.Handle, planHandle, StringComparison.Ordinal))
                return ToDto(current);   // already there: no write

            SubscriptionResponse migrated;
            try
            {
                migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                    },
                }, NoRetry, token);
            }
            catch (Exception ex) when (IsAmbiguousWrite(ex))
            {
                var reread = await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                if (reread?.Product?.Handle == planHandle) return ToDto(reread);
                throw new SubscriptionException(502, "The billing provider did not confirm the plan switch.", ex);
            }

            var sub = migrated.Subscription;
            try { sub = (await ReadSubscriptionAsync(subscriptionId, token)) ?? sub; }
            catch (SdkException ex) { _logger.LogWarning(ex, "Confirm read of subscription {SubscriptionId} failed", subscriptionId); }
            if (sub is null) throw new SubscriptionException(502, "The billing provider returned an unreadable subscription.");
            _logger.LogInformation("Subscription {SubscriptionId} switched", subscriptionId);
            return ToDto(sub);
        }
        catch (SdkException ex) { throw Translate(ex, "switch plan"); }
    }

    // ---- Card 5: cancel ------------------------------------------------------------------

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        using var cts = new CancellationTokenSource(WriteBudget);
        var token = cts.Token;
        try
        {
            var user = await GetUserAsync(userName);
            using var _ = await LockAsync(user.Id, token);
            var current = await LoadOwnedAsync(user.Id, subscriptionId, token);
            if (IsEnded(current.State))
                return ToDto(current);   // already ended: no write

            try
            {
                var resp = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, token);
                _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
                return ToDto(resp.Subscription ?? current);
            }
            catch (Exception ex) when (IsAmbiguousWrite(ex) || ex is ApiException<CancelSubscriptionError> { StatusCode: HttpStatusCode.UnprocessableEntity })
            {
                var reread = await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                if (reread is not null && IsEnded(reread.State)) return ToDto(reread);
                if (ex is SdkException sdk) throw Translate(sdk, "cancel");
                throw;
            }
        }
        catch (SdkException ex) { throw Translate(ex, "cancel"); }
    }

    // ---- helpers -------------------------------------------------------------------------

    private async Task<ApplicationUser> GetUserAsync(string? userName)
    {
        var user = string.IsNullOrEmpty(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    private async Task RequireOfferedAsync(string planHandle, CancellationToken ct)
    {
        var (plans, truncated) = await OfferedPlansAsync(ct);
        if (plans.Any(p => p.Handle == planHandle)) return;
        if (truncated) throw new SubscriptionException(502, "The plan catalog could not be fully read.");
        throw new SubscriptionException(400, "That is not a plan this shop offers.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return resp.Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var found = await FindCustomerIdAsync(user.Id, ct);
        if (found is int f) return f;

        var email = user.Email ?? user.UserName ?? user.Id;
        var local = email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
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
            }, NoRetry, ct);
            return created.Customer?.Id ?? throw new SubscriptionException(502, "The billing provider returned an unreadable customer.");
        }
        catch (Exception ex) when (ex is ApiException<CreateCustomerError> { StatusCode: HttpStatusCode.UnprocessableEntity } || IsAmbiguousWrite(ex))
        {
            // Reference already taken (another instance / dropped connection): find again.
            var again = await FindCustomerIdAsync(user.Id, CancellationToken.None);
            if (again is int a) return a;
            if (ex is SdkException sdk) throw Translate(sdk, "create customer");
            throw;
        }
    }

    private async Task<List<MaxioAdvancedBilling.Models.Subscription>> ListHeldAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription)
            .Where(s => s?.Product?.ProductFamily?.Handle is { } h && string.Equals(h, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
            .ToList()!;
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> FindLiveAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var held = await ListHeldAsync(customerId, ct);
        return held.FirstOrDefault(s => !IsEnded(s.State) && s.Product?.Handle == planHandle);
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try { return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription; }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    /// <summary>Reads a subscription and refuses (404, same as "does not exist") unless the caller holds it in this app's family.</summary>
    private async Task<MaxioAdvancedBilling.Models.Subscription> LoadOwnedAsync(string userId, int subscriptionId, CancellationToken ct)
    {
        var notFound = new SubscriptionException(404, "Subscription not found.");
        var customerId = await FindCustomerIdAsync(userId, ct) ?? throw notFound;
        var sub = await ReadSubscriptionAsync(subscriptionId, ct) ?? throw notFound;
        if (sub.Customer?.Id != customerId) throw notFound;
        if (!string.Equals(sub.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase)) throw notFound;
        return sub;
    }

    private static bool IsEnded(SubscriptionState? state) =>
        state is not null && (state == SubscriptionState.Canceled || state == SubscriptionState.Expired || state == SubscriptionState.FailedToCreate);

    private static bool IsAmbiguousWrite(Exception ex) =>
        ex is SdkConnectionException || (ex is ResponseDeserializationException r && (int)r.StatusCode < 300);

    private static async Task<IDisposable> LockAsync(string userId, CancellationToken ct)
    {
        var gate = UserLocks[(userId.GetHashCode() & int.MaxValue) % UserLocks.Length];
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private static PlanDto ToPlan(Product p) =>
        new(p.Handle!, p.Name, p.Description, p.PriceInCents, p.Interval, p.IntervalUnit?.Value);

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s) =>
        new(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents ?? s.Product?.PriceInCents,
            s.State?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt, s.CanceledAt);

    /// <summary>Maps an SDK failure to one caller-safe outcome. No SDK type name or URL reaches the caller.</summary>
    private SubscriptionException Translate(SdkException ex, string what)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var detail = Describe(api);
                if (status >= 500 || ex is ResponseDeserializationException && status < 300)
                {
                    _logger.LogError(ex, "Billing provider failure during {Operation} (status {Status})", what, status);
                    return new SubscriptionException(502, "The billing provider is unavailable.", ex);
                }
                if (status is 401 or 403)
                {
                    _logger.LogError(ex, "Billing provider rejected our credentials during {Operation}", what);
                    return new SubscriptionException(502, "The billing provider is unavailable.", ex);
                }
                if (status == 429)
                    return new SubscriptionException(503, "The billing provider is busy; try again shortly.", ex);
                if (ex is ApiException<ListProductsForProductFamilyError> && status == 404)
                {
                    _logger.LogError(ex, "Configured product family was not found");
                    return new SubscriptionException(502, "The billing catalog is misconfigured.", ex);
                }
                _logger.LogWarning("Billing provider refused {Operation} with {Status}: {Detail}", what, status, detail);
                return new SubscriptionException(status, detail ?? "The billing provider refused the request.", ex);
            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogError(ex, "Billing provider unreachable during {Operation}", what);
                return new SubscriptionException(503, "The billing provider did not answer.", ex);
            default:
                _logger.LogError(ex, "Billing integration failure during {Operation}", what);
                return new SubscriptionException(502, "The billing provider is unavailable.", ex);
        }
    }

    private static string? Describe(ApiException ex)
    {
        static string? Join(ErrorListResponseModel m) => string.Join("; ", m.Errors);
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var l): return Join(l);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var l): return Join(l);
            case ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out var u) && u.TryGetErrorListResponseModel(out var l): return Join(l);
            default: return null;
        }
    }
}
