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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing (system of record). Nothing is persisted locally:
/// the eShop user maps to a Maxio customer through a stable reference derived from the identity user id.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const string CUSTOMER_REFERENCE_PREFIX = "eshop-user-";
    private const int PLAN_PAGE_SIZE = 200;
    private const int PLAN_PAGE_CAP = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    // Writes are sent exactly once: no SDK-level resend on 503/429/etc.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private static readonly HashSet<string> NotLiveStates = new() { "canceled", "expired", "failed_to_create" };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly KeyedLocks _locks;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager,
        KeyedLocks locks,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _locks = locks;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Linked(ct);
        return await LoadPlansAsync(cts.Token);
    }

    private async Task<IReadOnlyList<SubscriptionPlanDto>> LoadPlansAsync(CancellationToken token)
    {
        var plans = new List<SubscriptionPlanDto>();
        for (var page = 1; page <= PLAN_PAGE_CAP; page++)
        {
            var current = page;
            var products = await Guard(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = current,
                    PerPage = PLAN_PAGE_SIZE,
                }, cancellationToken: token));

            plans.AddRange(products
                .Select(p => p.Product)
                .Where(p => !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Price = p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                }));

            if (products.Count < PLAN_PAGE_SIZE)
                return plans;
        }

        // Never hand back a silently truncated plan list.
        throw new SubscriptionException(502, "The plan list is too large to be served.");
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");

        var caller = await ResolveCallerAsync(userName);
        // A write flow runs on the budget alone: a client hang-up must not cut it after Maxio may have acted.
        using var cts = Linked(CancellationToken.None);
        var token = cts.Token;

        return await _locks.RunAsync(caller.Reference, async () =>
        {
            var plans = await LoadPlansAsync(token);
            if (!plans.Any(p => p.Handle == planHandle))
                throw new SubscriptionException(400, $"Unknown plan '{planHandle}'.");

            var customerId = await EnsureCustomerAsync(caller, token);

            var existing = await ListFamilySubscriptionsAsync(customerId, plans, token);
            var live = existing.Where(IsLive).ToList();
            var same = live.FirstOrDefault(s => s.Product?.Handle == planHandle);
            if (same != null)
            {
                _logger.LogInformation("Subscribe repeat: {Reference} already holds subscription {Id} on {Plan}", caller.Reference, same.Id, planHandle);
                return new SubscribeResult(ToDto(same), false);
            }
            if (live.Count > 0)
                throw new SubscriptionException(409, "You already hold an active subscription; switch plan instead.");

            Subscription created;
            try
            {
                var response = await Guard(() => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // Plans need no card on file: bill by invoice (remittance) rather than automatic card collection.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    }, requestOptions: SendOnce, cancellationToken: token), DetailOf);
                created = response.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.", outcomeUnknown: true);
            }
            catch (SubscriptionException ex) when (ex.OutcomeUnknown)
            {
                // Outcome unknown: one read decides whether the write landed.
                var after = await TryReadAsync(() => ListFamilySubscriptionsAsync(customerId, plans, token));
                var match = after?.Where(IsLive).FirstOrDefault(s => s.Product?.Handle == planHandle);
                if (match == null) throw;
                return new SubscribeResult(ToDto(match), false);
            }

            _logger.LogInformation("Subscribed {Reference} to {Plan}: subscription {Id}", caller.Reference, planHandle, created.Id);
            return new SubscribeResult(ToDto(created), true);
        }, token);
    }

    // ----------------------------------------------------- my-subscriptions

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct)
    {
        var caller = await ResolveCallerAsync(userName);
        using var cts = Linked(ct);
        var customerId = await FindCustomerIdAsync(caller.Reference, cts.Token);
        if (customerId == null)
            return Array.Empty<SubscriptionDto>();

        var plans = await LoadPlansAsync(cts.Token);
        var subs = await ListFamilySubscriptionsAsync(customerId.Value, plans, cts.Token);
        return subs.OrderBy(s => s.Id).Select(ToDto).ToList();
    }

    // --------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");

        var caller = await ResolveCallerAsync(userName);
        using var cts = Linked(CancellationToken.None);
        var token = cts.Token;

        return await _locks.RunAsync("subscription-" + subscriptionId, async () =>
        {
            var plans = await LoadPlansAsync(token);
            if (!plans.Any(p => p.Handle == planHandle))
                throw new SubscriptionException(400, $"Unknown plan '{planHandle}'.");

            var current = await ReadOwnedAsync(caller, subscriptionId, token);
            if (!IsLive(current))
                throw new SubscriptionException(409, "The subscription is not active.");
            if (current.Product?.Handle == planHandle)
                return ToDto(current); // already on that plan: the success

            try
            {
                var response = await Guard(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    }, requestOptions: SendOnce, cancellationToken: token), DetailOf);
                var migrated = response.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.", outcomeUnknown: true);
                _logger.LogInformation("Switched subscription {Id} of {Reference} to {Plan}", subscriptionId, caller.Reference, planHandle);
                return ToDto(migrated);
            }
            catch (SubscriptionException ex) when (ex.OutcomeUnknown)
            {
                var after = await TryReadAsync(() => ReadSubscriptionAsync(subscriptionId, token));
                if (after != null && IsLive(after) && after.Product?.Handle == planHandle)
                    return ToDto(after);
                throw;
            }
        }, token);
    }

    // --------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId)
    {
        var caller = await ResolveCallerAsync(userName);
        using var cts = Linked(CancellationToken.None);
        var token = cts.Token;

        return await _locks.RunAsync("subscription-" + subscriptionId, async () =>
        {
            var current = await ReadOwnedAsync(caller, subscriptionId, token);
            if (IsCanceled(current))
                return ToDto(current); // already canceled: the success

            try
            {
                var response = await Guard(() => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    requestOptions: SendOnce, cancellationToken: token));
                var canceled = response.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.", outcomeUnknown: true);
                _logger.LogInformation("Canceled subscription {Id} of {Reference}", subscriptionId, caller.Reference);
                return ToDto(canceled);
            }
            catch (SubscriptionException ex) when (ex.OutcomeUnknown || ex.Status == 422)
            {
                var after = await TryReadAsync(() => ReadSubscriptionAsync(subscriptionId, token));
                if (after != null && IsCanceled(after))
                    return ToDto(after);
                throw;
            }
        }, token);
    }

    // -------------------------------------------------------------- helpers

    private sealed record Caller(string Reference, string Email, string FirstName, string LastName);

    private async Task<Caller> ResolveCallerAsync(string userName)
    {
        var user = string.IsNullOrEmpty(userName) ? null : await _userManager.FindByNameAsync(userName);
        if (user == null)
            throw new SubscriptionException(401, "Unknown user.");

        var email = user.Email ?? user.UserName ?? userName;
        var local = email.Split('@')[0];
        if (string.IsNullOrWhiteSpace(local)) local = "eShop";
        return new Caller(CUSTOMER_REFERENCE_PREFIX + user.Id, email, local, "Customer");
    }

    private static CancellationTokenSource Linked(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>Customer id for the reference, or null when Maxio has none. Never creates.</summary>
    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken token)
    {
        try
        {
            var response = await Guard(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: token));
            var customer = response.Customer;
            if (customer?.Id == null || customer.Reference != reference)
                return null;
            return customer.Id;
        }
        catch (SubscriptionException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(Caller caller, CancellationToken token)
    {
        var existing = await FindCustomerIdAsync(caller.Reference, token);
        if (existing != null) return existing.Value;

        try
        {
            var response = await Guard(() => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = caller.FirstName,
                            LastName = caller.LastName,
                            Email = caller.Email,
                            Reference = caller.Reference,
                        },
                    },
                }, requestOptions: SendOnce, cancellationToken: token));
            var id = response.Customer?.Id ?? throw new SubscriptionException(502, "Billing returned no customer.", outcomeUnknown: true);
            _logger.LogInformation("Created Maxio customer {Id} for {Reference}", id, caller.Reference);
            return id;
        }
        catch (SubscriptionException)
        {
            // Raced, dropped, or refused: one read decides whether the customer exists after all.
            var after = await TryReadAsync(() => FindCustomerIdAsync(caller.Reference, token));
            if (after != null) return after.Value;
            throw;
        }
    }

    private async Task<List<Subscription>> ListFamilySubscriptionsAsync(int customerId, IReadOnlyList<SubscriptionPlanDto> plans, CancellationToken token)
    {
        var handles = plans.Select(p => p.Handle).ToHashSet();
        var all = await Guard(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: token));
        return all
            .Select(r => r.Subscription)
            .Where(s => s?.Product?.Handle != null && handles.Contains(s.Product.Handle))
            .Select(s => s!)
            .ToList();
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken token)
    {
        var response = await Guard(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: token));
        return response.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.");
    }

    /// <summary>Reads a subscription and proves the caller owns it; unknown and foreign ids are both a 404.</summary>
    private async Task<Subscription> ReadOwnedAsync(Caller caller, int id, CancellationToken token)
    {
        var customerId = await FindCustomerIdAsync(caller.Reference, token);
        if (customerId == null)
            throw new SubscriptionException(404, "Subscription not found.");

        Subscription sub;
        try { sub = await ReadSubscriptionAsync(id, token); }
        catch (SubscriptionException ex) when (ex.Status == 404)
        {
            throw new SubscriptionException(404, "Subscription not found.");
        }

        var owned = sub.Customer?.Id == customerId || (sub.Customer?.Reference != null && sub.Customer.Reference == caller.Reference);
        if (!owned)
        {
            _logger.LogWarning("Ownership mismatch: {Reference} tried subscription {Id}", caller.Reference, id);
            throw new SubscriptionException(404, "Subscription not found.");
        }
        return sub;
    }

    private static async Task<T?> TryReadAsync<T>(Func<Task<T>> read)
    {
        try { return await read(); }
        catch (SubscriptionException) { return default; }
    }

    private static bool IsLive(Subscription s) => s.State != null && !NotLiveStates.Contains(s.State.Value);
    private static bool IsCanceled(Subscription s) => s.State?.Value == "canceled";

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents,
        Price = s.ProductPriceInCents.HasValue ? s.ProductPriceInCents.Value / 100m : null,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    private static string? DetailOf(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m1):
                return string.Join("; ", m1.Errors);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m2):
                return string.Join("; ", m2.Errors);
            default:
                return null;
        }
    }

    /// <summary>
    /// The one ladder converting SDK failures to caller-safe failures. 401/403/429 are our credentials/quota, so they
    /// surface as 5xx; other 4xx are the caller's to fix; transport failures and unreadable 2xx bodies are "outcome unknown".
    /// </summary>
    private async Task<T> Guard<T>(Func<Task<T>> call, Func<ApiException, string?>? detail = null)
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "Unreadable Maxio response ({Status})", status);
            if (status is >= 200 and < 300)
                throw new SubscriptionException(502, "The billing system returned an unreadable response.", outcomeUnknown: true, inner: ex);
            throw Map(status, null, ex);
        }
        catch (ApiException ex)
        {
            throw Map((int)ex.StatusCode, detail?.Invoke(ex), ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(504, "The billing system did not answer in time.", outcomeUnknown: true, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(502, "The billing system is unreachable.", outcomeUnknown: true, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applicable");
            throw new SubscriptionException(502, "The billing system is not available.", inner: ex);
        }
        catch (OperationCanceledException ex)
        {
            // Budget expired (a caller hang-up on a read also lands here; the response is then moot).
            throw new SubscriptionException(504, "The billing system did not answer in time.", outcomeUnknown: true, inner: ex);
        }
    }

    private SubscriptionException Map(int status, string? detail, Exception inner)
    {
        if (status is 401 or 403)
        {
            _logger.LogError("Maxio rejected our credentials ({Status})", status);
            return new SubscriptionException(502, "The billing system is not available.", inner: inner);
        }
        if (status == 429)
            return new SubscriptionException(503, "The billing system is busy; try again shortly.", inner: inner);
        if (status == 404)
            return new SubscriptionException(404, "Not found.", inner: inner);
        if (status is >= 400 and < 500)
        {
            _logger.LogWarning("Maxio refused the request ({Status}): {Detail}", status, detail);
            var code = status == 422 ? 422 : status;
            return new SubscriptionException(code, string.IsNullOrEmpty(detail) ? "The billing system refused the request." : detail, inner: inner);
        }
        _logger.LogError(inner, "Maxio error ({Status})", status);
        return new SubscriptionException(502, "The billing system returned an error.", inner: inner);
    }
}
