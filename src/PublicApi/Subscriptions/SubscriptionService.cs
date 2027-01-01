using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<Shopper> ResolveShopperAsync(ClaimsPrincipal principal);
    Task<PlansResult> GetPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(Shopper shopper, string? planHandle);
    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(Shopper shopper, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(Shopper shopper, int subscriptionId, string? planHandle);
    Task<SubscriptionDto> CancelAsync(Shopper shopper, int subscriptionId);
}

/// <summary>
/// Maxio is the system of record. Every write runs through <see cref="InFlight"/>: overlapping identical
/// requests share one provider write; inside it the user's live records are read first and re-read after
/// a dropped call or refusal. Nothing is kept between requests.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly InFlight _inFlight;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, InFlight inFlight,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _inFlight = inFlight;
        _users = users;
        _logger = logger;
    }

    public async Task<Shopper> ResolveShopperAsync(ClaimsPrincipal principal)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name) ?? principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new SubscriptionException(SubscriptionFailure.Invalid, "The token carries no user name.");
        var user = await _users.FindByNameAsync(name)
            ?? throw new SubscriptionException(SubscriptionFailure.Invalid, "Unknown user.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionException(SubscriptionFailure.Invalid, "The user has no email address, which Maxio requires.");
        var local = user.Email.Split('@')[0];
        return new Shopper(user.Id, user.Email, string.IsNullOrWhiteSpace(local) ? "eShop" : local, "eShop");
    }

    public Task<PlansResult> GetPlansAsync(CancellationToken ct) =>
        Guard(() => Bounded(ReadBudget, ct, t => ListPlans(t)));

    public async Task<SubscriptionDto> SubscribeAsync(Shopper shopper, string? planHandle)
    {
        var handle = RequirePlanHandle(planHandle);
        var plans = await GetPlansAsync(CancellationToken.None);
        RequireOffered(plans, handle);
        return await Guard(() => _inFlight.Share($"subscribe:{shopper.UserId}:{handle}", () =>
            Bounded(CallBudget, CancellationToken.None, t => SubscribeCore(shopper, handle, t))));
    }

    public Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(Shopper shopper, CancellationToken ct) =>
        Guard(() => Bounded(ReadBudget, ct, async t =>
        {
            var customerId = await FindCustomer(shopper.UserId, t);
            if (customerId is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptions(customerId.Value, t);
            return subs.Select(ToDto).ToList();
        }));

    public async Task<SubscriptionDto> SwitchAsync(Shopper shopper, int subscriptionId, string? planHandle)
    {
        var handle = RequirePlanHandle(planHandle);
        var plans = await GetPlansAsync(CancellationToken.None);
        RequireOffered(plans, handle);
        return await Guard(() => _inFlight.Share($"switch:{shopper.UserId}:{subscriptionId}:{handle}", () =>
            Bounded(CallBudget, CancellationToken.None, t => SwitchCore(shopper, subscriptionId, handle, t))));
    }

    public Task<SubscriptionDto> CancelAsync(Shopper shopper, int subscriptionId) =>
        Guard(() => _inFlight.Share($"cancel:{shopper.UserId}:{subscriptionId}", () =>
            Bounded(CallBudget, CancellationToken.None, t => CancelCore(shopper, subscriptionId, t))));

    // ---- write cores (run inside InFlight) ---------------------------------------------------

    private async Task<SubscriptionDto> SubscribeCore(Shopper shopper, string handle, CancellationToken ct)
    {
        var customerId = await EnsureCustomer(shopper, ct);

        var held = Match(await ListSubscriptions(customerId, ct), s => IsLive(s) && HasHandle(s, handle));
        if (held is not null)
        {
            _logger.LogInformation("Subscribe: user {UserId} already holds live subscription {SubscriptionId} on {Plan}", shopper.UserId, held.Id, handle);
            return ToDto(held);
        }

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        // Remittance (invoice) collection: no card capture is needed at signup (plans do not require a payment method).
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                        }
                    }
                }, NoRetry, ct);
            var created = response.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no subscription.");
            _logger.LogInformation("Subscribe: user {UserId} subscribed {SubscriptionId} to {Plan}", shopper.UserId, created.Id, handle);
            return ToDto(created);
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException)
        {
            _logger.LogWarning(ex, "Subscribe to {Plan} was not confirmed ({Detail}); reading what the user holds", handle, Detail(ex));
            var now = Match(await ListSubscriptions(customerId, CancellationToken.None), s => IsLive(s) && HasHandle(s, handle));
            if (now is not null) return ToDto(now);
            throw;
        }
    }

    private async Task<SubscriptionDto> SwitchCore(Shopper shopper, int subscriptionId, string handle, CancellationToken ct)
    {
        var sub = await RequireOwned(shopper, subscriptionId, ct);
        if (!IsLive(sub))
            throw new SubscriptionException(SubscriptionFailure.Conflict, "The subscription is not active and cannot be switched.");
        if (HasHandle(sub, handle)) return ToDto(sub);

        try
        {
            var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true }
                    }
                }, NoRetry, ct);
            var migrated = response.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no subscription.");
            _logger.LogInformation("Switch: user {UserId} moved subscription {SubscriptionId} to {Plan}", shopper.UserId, subscriptionId, handle);
            return ToDto(migrated);
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException)
        {
            _logger.LogWarning(ex, "Switch of {SubscriptionId} to {Plan} was not confirmed ({Detail}); reading what the user holds", subscriptionId, handle, Detail(ex));
            var now = await FindOwned(shopper, subscriptionId, CancellationToken.None);
            if (now is not null && HasHandle(now, handle)) return ToDto(now);
            throw;
        }
    }

    private async Task<SubscriptionDto> CancelCore(Shopper shopper, int subscriptionId, CancellationToken ct)
    {
        var sub = await RequireOwned(shopper, subscriptionId, ct);
        if (!IsLive(sub)) return ToDto(sub);

        try
        {
            var response = await _client.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                NoRetry, ct);
            _logger.LogInformation("Cancel: user {UserId} cancelled subscription {SubscriptionId}", shopper.UserId, subscriptionId);
            return ToDto(response.Subscription ?? sub);
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException)
        {
            _logger.LogWarning(ex, "Cancel of {SubscriptionId} was not confirmed; reading what the user holds", subscriptionId);
            var now = await FindOwned(shopper, subscriptionId, CancellationToken.None);
            if (now is not null && !IsLive(now)) return ToDto(now);
            throw;
        }
    }

    // ---- reads ---------------------------------------------------------------------------------

    private async Task<PlansResult> ListPlans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);
            plans.AddRange(batch.Select(b => b.Product)
                .Where(p => p is { Handle: not null } && p.ArchivedAt is null)
                .Select(p => new PlanDto
                {
                    Handle = p!.Handle!,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                }));
            if (batch.Count < PerPage) break;
            if (page >= MaxPages) { truncated = true; break; }
        }
        return new PlansResult { Plans = plans, IsTruncated = truncated };
    }

    private async Task<int?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return response.Customer?.Id;
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException && ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<int> EnsureCustomer(Shopper shopper, CancellationToken ct) =>
        _inFlight.Share($"customer:{shopper.UserId}", async () =>
        {
            var existing = await FindCustomer(shopper.UserId, ct);
            if (existing is not null) return existing.Value;
            try
            {
                var created = await _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                            {
                                FirstName = shopper.FirstName,
                                LastName = shopper.LastName,
                                Email = shopper.Email,
                                Reference = shopper.UserId,
                            }
                        }
                    }, NoRetry, ct);
                return created.Customer?.Id ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no customer.");
            }
            catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException)
            {
                _logger.LogWarning(ex, "Customer create for user {UserId} not confirmed; reading it back", shopper.UserId);
                var now = await FindCustomer(shopper.UserId, CancellationToken.None);
                if (now is not null) return now.Value;
                throw;
            }
        });

    private async Task<IReadOnlyList<Subscription>> ListSubscriptions(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription?> FindOwned(Shopper shopper, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomer(shopper.UserId, ct);
        if (customerId is null) return null;
        return Match(await ListSubscriptions(customerId.Value, ct), s => s.Id == subscriptionId);
    }

    private async Task<Subscription> RequireOwned(Shopper shopper, int subscriptionId, CancellationToken ct) =>
        await FindOwned(shopper, subscriptionId, ct)
        ?? throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");

    // ---- helpers ---------------------------------------------------------------------------------

    /// <summary>Provider validation text for our logs only; never returned to callers.</summary>
    private static string Detail(Exception ex) => ex switch
    {
        ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> a when a.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> a when a.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        _ => ex.GetType().Name,
    };

    private static Subscription? Match(IEnumerable<Subscription> subs, Func<Subscription, bool> predicate) => subs.FirstOrDefault(predicate);

    private static bool HasHandle(Subscription s, string handle) =>
        string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private static bool IsLive(Subscription s) =>
        s.State?.Value is not ("canceled" or "expired" or "failed_to_create");

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
    };

    private static string RequirePlanHandle(string? handle) =>
        string.IsNullOrWhiteSpace(handle)
            ? throw new SubscriptionException(SubscriptionFailure.Invalid, "A plan handle is required.")
            : handle.Trim();

    private static void RequireOffered(PlansResult plans, string handle)
    {
        if (plans.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) return;
        throw plans.IsTruncated
            ? new SubscriptionException(SubscriptionFailure.Unavailable, "The plan list could not be read completely; try again later.")
            : new SubscriptionException(SubscriptionFailure.NotOffered, "That plan is not offered.");
    }

    private static async Task<T> Bounded<T>(TimeSpan budget, CancellationToken ct, Func<CancellationToken, Task<T>> call)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);
        return await call(cts.Token);
    }

    /// <summary>The one place SDK failures become caller-safe ones.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (SubscriptionException) { throw; }
        catch (ApiException ex)
        {
            _logger.LogError(ex, "Maxio answered {Status}", (int)ex.StatusCode);
            var failure = (int)ex.StatusCode switch
            {
                404 => SubscriptionFailure.NotFound,
                400 or 422 => SubscriptionFailure.Rejected,
                _ => SubscriptionFailure.Unavailable,
            };
            throw new SubscriptionException(failure,
                failure == SubscriptionFailure.Rejected ? "Billing rejected the request." :
                failure == SubscriptionFailure.NotFound ? "Not found in billing." : "Billing is unavailable.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new SubscriptionException(SubscriptionFailure.Timeout, "Billing did not answer in time; check your subscriptions before retrying.", ex);
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            _logger.LogError(ex, "Maxio call failed");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is unavailable.", ex);
        }
    }
}
