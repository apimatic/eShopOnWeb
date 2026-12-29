using System;
using System.Collections.Generic;
using System.Linq;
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
/// Subscription billing on Maxio Advanced Billing (system of record; no local mapping store).
/// Customer reference = Identity user id taken from the JWT identity; ownership = membership in the
/// caller's own Maxio customer's subscriptions (restricted to the configured product family).
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPlanPages = 10;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    // Every write passes this: the SDK never resends it.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SubscriptionTurns _turns;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager, SubscriptionTurns turns, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _turns = turns;
        _logger = logger;
    }

    // ---------- plans ----------

    public Task<PlanList> GetPlansAsync(CancellationToken ct) =>
        Guarded(async () =>
        {
            using var budget = new CancellationTokenSource(CallBudget);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
            var (products, truncated) = await WalkPlansAsync(read.Token);
            return new PlanList(products.Select(ToPlan).ToList(), truncated);
        });

    // ---------- subscribe ----------

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) =>
        Guarded(async () =>
        {
            using var budget = new CancellationTokenSource(CallBudget);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
            var caller = await ResolveCallerAsync(userName);

            // Invariant: the plan must be one this application offers (before anything is sent to Maxio).
            var (products, truncated) = await WalkPlansAsync(read.Token);
            if (string.IsNullOrWhiteSpace(planHandle))
            {
                if (products.Count != 1)
                    throw new SubscriptionApiException(422, "planHandle is required.");
                planHandle = products[0].Handle;
            }
            var plan = FindPlan(products, truncated, planHandle!);

            return await _turns.Take(caller.Key, async () =>
            {
                var customerId = await EnsureCustomerAsync(caller, read.Token, budget.Token);

                async Task<SubscriptionResponse?> FindLive() =>
                    (await ListOwnedAsync(customerId, read.Token))
                        .FirstOrDefault(s => IsPlan(s, plan.Handle!) && IsLive(s.Subscription!.State));

                // Repeat: already holds a live subscription to this plan -> that is the success.
                var existing = await FindLive();
                if (existing != null) return ToDto(existing.Subscription!);

                var request = new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            // No card capture in this flow: collect by invoice (remittance) rather than
                            // automatic card charging, so a paid plan can be created without a payment method.
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                        }
                    }
                };

                SubscriptionResponse? created = null;
                try
                {
                    created = await _client.Subscriptions.CreateSubscription(request, SendOnce, budget.Token);
                }
                catch (ApiException<CreateSubscriptionError> ex)
                {
                    throw RejectedWrite(ex, ex.Error.TryGetErrorListResponseModel(out var m) ? m : null);
                }
                catch (Exception ex) when (IsAmbiguous(ex))
                {
                    var found = await FindLive();
                    if (found != null) return ToDto(found.Subscription!);
                    throw Unknown(ex);
                }

                var sub = created?.Subscription;
                if (sub == null) throw new SubscriptionApiException(502, "Billing provider returned an incomplete answer.");
                _logger.LogInformation("Subscribed user {Caller} to {Plan}: subscription {Id} state {State}",
                    caller.Key, plan.Handle, sub.Id, sub.State?.Value);
                return ToDto(sub);
            }, ct);
        });

    // ---------- list ----------

    public Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Guarded<IReadOnlyList<SubscriptionDto>>(async () =>
        {
            using var budget = new CancellationTokenSource(CallBudget);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
            var caller = await ResolveCallerAsync(userName);
            var customerId = await FindCustomerIdAsync(caller.Key, read.Token);
            if (customerId == null) return Array.Empty<SubscriptionDto>();
            return (await ListOwnedAsync(customerId.Value, read.Token)).Select(s => ToDto(s.Subscription!)).ToList();
        });

    // ---------- switch ----------

    public Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Guarded(async () =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionApiException(422, "planHandle is required.");
            using var budget = new CancellationTokenSource(CallBudget);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
            var caller = await ResolveCallerAsync(userName);

            // Invariant: the target plan must be one this application offers.
            var (products, truncated) = await WalkPlansAsync(read.Token);
            var plan = FindPlan(products, truncated, planHandle);

            // Invariant: the subscription must belong to the caller.
            await RequireOwnedAsync(caller.Key, subscriptionId, read.Token);

            return await _turns.Take("sub:" + subscriptionId, async () =>
            {
                async Task<Subscription> Current() =>
                    (await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: read.Token)).Subscription
                    ?? throw new SubscriptionApiException(502, "Billing provider returned an incomplete answer.");

                var before = await Current();
                if (!IsLive(before.State))
                    throw new SubscriptionApiException(422, "The subscription is not active.");
                if (before.Product?.Handle == plan.Handle) return ToDto(before);   // already on the plan: repeat

                var request = new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                    }
                };

                try
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(request, SendOnce, budget.Token);
                    var sub = migrated.Subscription ?? throw new SubscriptionApiException(502, "Billing provider returned an incomplete answer.");
                    _logger.LogInformation("Subscription {Id} of {Caller} moved to {Plan}", subscriptionId, caller.Key, plan.Handle);
                    return ToDto(sub);
                }
                catch (ApiException<MigrateSubscriptionProductError> ex)
                {
                    throw RejectedWrite(ex, ex.Error.TryGetErrorListResponseModel(out var m) ? m : null);
                }
                catch (Exception ex) when (IsAmbiguous(ex))
                {
                    var after = await Current();
                    if (after.Product?.Handle == plan.Handle) return ToDto(after);
                    throw Unknown(ex);
                }
            }, ct);
        });

    // ---------- cancel ----------

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Guarded(async () =>
        {
            using var budget = new CancellationTokenSource(CallBudget);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
            var caller = await ResolveCallerAsync(userName);
            await RequireOwnedAsync(caller.Key, subscriptionId, read.Token);

            return await _turns.Take("sub:" + subscriptionId, async () =>
            {
                async Task<Subscription> Current() =>
                    (await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: read.Token)).Subscription
                    ?? throw new SubscriptionApiException(502, "Billing provider returned an incomplete answer.");

                var before = await Current();
                if (before.State == SubscriptionState.Canceled) return ToDto(before);   // already canceled: repeat

                try
                {
                    var canceled = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, budget.Token);
                    var sub = canceled.Subscription ?? await Current();
                    _logger.LogInformation("Subscription {Id} of {Caller} canceled, state {State}", subscriptionId, caller.Key, sub.State?.Value);
                    return ToDto(sub);
                }
                catch (ApiException<CancelSubscriptionError> ex)
                {
                    throw RejectedWrite(ex, null);
                }
                catch (Exception ex) when (IsAmbiguous(ex))
                {
                    var after = await Current();
                    if (after.State == SubscriptionState.Canceled) return ToDto(after);
                    throw Unknown(ex);
                }
            }, ct);
        });

    // ---------- helpers: customer ----------

    private sealed record Caller(string Key, string Email);

    private async Task<Caller> ResolveCallerAsync(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        if (user == null) throw new SubscriptionApiException(401, "Unknown user.");
        return new Caller(user.Id, user.Email ?? user.UserName ?? user.Id);
    }

    private async Task<int?> FindCustomerIdAsync(string key, CancellationToken readCt)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = key }, cancellationToken: readCt);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(Caller caller, CancellationToken readCt, CancellationToken writeCt)
    {
        var id = await FindCustomerIdAsync(caller.Key, readCt);
        if (id != null) return id.Value;

        var local = caller.Email.Split('@')[0];
        var request = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    // eShop identities carry no names; Maxio requires them.
                    FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                    LastName = "eShopOnWeb",
                    Email = caller.Email,
                    Reference = caller.Key,
                }
            }
        };

        try
        {
            var created = await _client.Customers.CreateCustomer(request, SendOnce, writeCt);
            if (created.Customer.Id is int createdId) return createdId;
        }
        catch (ApiException<CreateCustomerError> ex) when ((int)ex.StatusCode == 422)
        {
            // possibly "reference already exists": the read below decides
            var again = await FindCustomerIdAsync(caller.Key, readCt);
            if (again != null) return again.Value;
            throw new SubscriptionApiException(422, "The billing provider rejected the customer details.", ex);
        }
        catch (Exception ex) when (IsAmbiguous(ex))
        {
            var again = await FindCustomerIdAsync(caller.Key, readCt);
            if (again != null) return again.Value;
            throw Unknown(ex);
        }

        var reread = await FindCustomerIdAsync(caller.Key, readCt);
        return reread ?? throw new SubscriptionApiException(502, "Billing provider returned an incomplete answer.");
    }

    private async Task<List<SubscriptionResponse>> ListOwnedAsync(int customerId, CancellationToken readCt)
    {
        var all = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: readCt);
        return all.Where(s => s.Subscription != null
                && string.Equals(s.Subscription.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle,
                    StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private async Task RequireOwnedAsync(string key, int subscriptionId, CancellationToken readCt)
    {
        var customerId = await FindCustomerIdAsync(key, readCt);
        if (customerId != null)
        {
            var owned = await ListOwnedAsync(customerId.Value, readCt);
            if (owned.Any(s => s.Subscription!.Id == subscriptionId)) return;
        }
        throw new SubscriptionApiException(404, "Subscription not found.");   // never reveal other users' ids
    }

    // ---------- helpers: plans ----------

    private async Task<(List<Product> Products, bool Truncated)> WalkPlansAsync(CancellationToken readCt)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: readCt);
            plans.AddRange(items.Select(i => i.Product)
                .Where(p => p != null && p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle)));
            if (items.Count < PerPage) return (plans, false);
        }
        return (plans, true);
    }

    private static Product FindPlan(List<Product> products, bool truncated, string handle)
    {
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        if (truncated)
            throw new SubscriptionApiException(503, "Plan catalog could not be fully read; try again later.");
        throw new SubscriptionApiException(422, $"Unknown plan '{handle}'.");
    }

    // ---------- helpers: states & mapping ----------

    private static bool IsLive(SubscriptionState? state) =>
        state == null || !(state == SubscriptionState.Canceled || state == SubscriptionState.Expired
            || state == SubscriptionState.FailedToCreate || state == SubscriptionState.TrialEnded);

    private static bool IsPlan(SubscriptionResponse r, string handle) =>
        string.Equals(r.Subscription?.Product?.Handle, handle, StringComparison.Ordinal);

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle ?? string.Empty,
        PlanName = s.Product?.Name ?? string.Empty,
        PriceInCents = s.Product?.PriceInCents ?? 0,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        State = s.State?.Value ?? string.Empty,
        NextBillingDate = s.NextAssessmentAt,
    };

    // ---------- helpers: errors ----------

    private static bool IsAmbiguous(Exception ex) =>
        ex is SdkConnectionException || ex is ResponseDeserializationException { StatusCode: >= System.Net.HttpStatusCode.OK and < System.Net.HttpStatusCode.MultipleChoices };

    private SubscriptionApiException Unknown(Exception ex)
    {
        _logger.LogError(ex, "Billing write outcome unknown");
        return new SubscriptionApiException(502, "The outcome of the request is unknown; check your subscriptions before retrying.", ex);
    }

    private SubscriptionApiException RejectedWrite(ApiException ex, ErrorListResponseModel? errors)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Billing provider answered {Status} to {Method}", status, ex.Method);
        if (status == 401 || status == 403 || status == 429 || status >= 500)
            return Translate(ex);
        var message = errors is { Errors.Count: > 0 } ? string.Join("; ", errors.Errors) : "The billing provider rejected the request.";
        return new SubscriptionApiException(status, message, ex);
    }

    private SubscriptionApiException Translate(Exception ex)
    {
        switch (ex)
        {
            case SubscriptionApiException known:
                return known;
            case ApiException api:
                var status = (int)api.StatusCode;
                _logger.LogWarning("Billing provider answered {Status} to {Method}", status, api.Method);
                if (status == 401 || status == 403) return new SubscriptionApiException(502, "Billing provider unavailable.", ex);
                if (status == 429) return new SubscriptionApiException(503, "Billing temporarily unavailable.", ex);
                if (status == 404) return new SubscriptionApiException(404, "Not found.", ex);
                if (status >= 400 && status < 500) return new SubscriptionApiException(status, "The billing provider rejected the request.", ex);
                return new SubscriptionApiException(502, "Billing provider error.", ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Billing provider timed out");
                return new SubscriptionApiException(504, "Billing provider did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Billing provider unreachable");
                return new SubscriptionApiException(502, "Billing provider unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Billing credentials missing or rejected");
                return new SubscriptionApiException(502, "Billing provider unavailable.", ex);
            case OperationCanceledException:
                return new SubscriptionApiException(504, "The request timed out.", ex);
            default:
                _logger.LogError(ex, "Unexpected billing failure");
                return new SubscriptionApiException(500, "Unexpected error.", ex);
        }
    }

    /// <summary>One boundary converting every SDK failure into a SubscriptionApiException.</summary>
    private async Task<T> Guarded<T>(Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (SubscriptionApiException)
        {
            throw;
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            throw Translate(ex);
        }
    }
}
