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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlanListResult> GetPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(ShopperIdentity shopper, CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(ShopperIdentity shopper, string planHandle);
    Task<SubscriptionDto> SwitchPlanAsync(ShopperIdentity shopper, int subscriptionId, string planHandle);
    Task<SubscriptionDto> CancelAsync(ShopperIdentity shopper, int subscriptionId);
}

/// <summary>
/// Maxio-backed subscriptions. The Maxio customer `reference` is the shopper's identity string, so the link
/// between eShop user and Maxio customer needs no local storage. Every write is settled by a read of what the
/// provider holds (before the write, and again after a refusal or a dropped call).
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PLANS_PER_PAGE = 200;
    private const int MAX_PLAN_PAGES = 10;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly KeyedLock _locks = new();

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------- reads ----------

    public async Task<PlanListResult> GetPlansAsync(CancellationToken ct)
    {
        using var cts = Budget(ct);
        return await ReadPlansAsync(cts.Token);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(ShopperIdentity shopper, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var customer = await FindCustomerAsync(shopper.Reference, cts.Token);
        if (customer?.Id is null) return Array.Empty<SubscriptionDto>();
        var subs = await ListSubscriptionsAsync(customer.Id.Value, cts.Token);
        return subs.Select(ToDto).ToList();
    }

    // ---------- writes ----------

    public async Task<SubscriptionDto> SubscribeAsync(ShopperIdentity shopper, string planHandle)
    {
        using var cts = new CancellationTokenSource(CallBudget); // writes run on the budget, not the caller's abort token
        var ct = cts.Token;

        var plans = await ReadPlansAsync(ct);
        RequireOffered(plans, planHandle);

        using var _ = await _locks.AcquireAsync("subscribe:" + shopper.Reference, ct);

        var customerId = await EnsureCustomerAsync(shopper, ct);

        var held = FindHeld(await ListSubscriptionsAsync(customerId, ct), planHandle);
        if (held is not null)
        {
            _logger.LogInformation("Subscribe: shopper already holds plan {Plan} (subscription {Id})", planHandle, held.Id);
            return ToDto(held);
        }

        _logger.LogInformation("Subscribe: creating subscription to {Plan}", planHandle);
        var created = await WriteAsync(
            "create subscription",
            async () => (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription { ProductHandle = planHandle, CustomerId = customerId, PaymentCollectionMethod = CollectionMethod.Remittance },
                },
            }, cancellationToken: ct)).Subscription,
            async () => FindHeld(await ListSubscriptionsAsync(customerId, ct), planHandle));
        return ToDto(created);
    }

    public async Task<SubscriptionDto> SwitchPlanAsync(ShopperIdentity shopper, int subscriptionId, string planHandle)
    {
        using var cts = new CancellationTokenSource(CallBudget);
        var ct = cts.Token;

        var plans = await ReadPlansAsync(ct);
        RequireOffered(plans, planHandle);

        using var _ = await _locks.AcquireAsync("sub:" + subscriptionId, ct);

        var current = await RequireOwnedAsync(shopper, subscriptionId, ct);
        if (HandleOf(current) is { } h && string.Equals(h, planHandle, StringComparison.OrdinalIgnoreCase) && !IsTerminal(current))
        {
            _logger.LogInformation("Switch: subscription {Id} already on {Plan}", subscriptionId, planHandle);
            return ToDto(current);
        }
        if (IsTerminal(current))
            throw new SubscriptionException(409, "The subscription is no longer active and cannot be switched.");

        _logger.LogInformation("Switch: migrating subscription {Id} to {Plan}", subscriptionId, planHandle);
        var migrated = await WriteAsync(
            "migrate subscription",
            async () => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = subscriptionId,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                },
            }, cancellationToken: ct)).Subscription,
            async () =>
            {
                var s = await ReadSubscriptionAsync(subscriptionId, ct);
                return HandleOf(s) is { } hh && string.Equals(hh, planHandle, StringComparison.OrdinalIgnoreCase) ? s : null;
            });
        return ToDto(migrated);
    }

    public async Task<SubscriptionDto> CancelAsync(ShopperIdentity shopper, int subscriptionId)
    {
        using var cts = new CancellationTokenSource(CallBudget);
        var ct = cts.Token;

        using var _ = await _locks.AcquireAsync("sub:" + subscriptionId, ct);

        var current = await RequireOwnedAsync(shopper, subscriptionId, ct);
        if (IsCanceled(current))
        {
            _logger.LogInformation("Cancel: subscription {Id} already canceled", subscriptionId);
            return ToDto(current);
        }

        _logger.LogInformation("Cancel: canceling subscription {Id}", subscriptionId);
        var canceled = await WriteAsync(
            "cancel subscription",
            async () => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
            {
                SubscriptionId = subscriptionId,
            }, cancellationToken: ct)).Subscription,
            async () =>
            {
                var s = await ReadSubscriptionAsync(subscriptionId, ct);
                return IsCanceled(s) ? s : null;
            });
        return ToDto(canceled);
    }

    // ---------- provider reads ----------

    private async Task<PlanListResult> ReadPlansAsync(CancellationToken ct)
    {
        var result = new PlanListResult();
        for (var page = 1; ; page++)
        {
            if (page > MAX_PLAN_PAGES) { result.Truncated = true; break; }
            var products = await CallAsync(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PLANS_PER_PAGE,
                }, cancellationToken: ct));
            foreach (var p in products.Select(r => r.Product))
            {
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                result.Plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    PriceInCents = p.PriceInCents,
                    Price = p.PriceInCents / 100m,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }
            if (products.Count < PLANS_PER_PAGE) break;
        }
        if (result.Truncated)
            _logger.LogWarning("Plan list truncated at {Pages} pages", MAX_PLAN_PAGES);
        return result;
    }

    private void RequireOffered(PlanListResult plans, string planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");
        if (plans.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase)))
            return;
        if (plans.Truncated)
            throw new SubscriptionException(503, "The plan catalog could not be fully read; try again later.");
        throw new SubscriptionException(400, $"'{planHandle}' is not an available plan.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await CallAsync(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct))).Customer;
        }
        catch (SubscriptionException e) when (e.ProviderStatus == HttpStatusCode.NotFound)
        {
            return null; // only a 404 means "no such customer"; anything else is a provider failure
        }
    }

    private async Task<int> EnsureCustomerAsync(ShopperIdentity shopper, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(shopper.Reference, ct);
        if (existing?.Id is { } id) return id;

        var email = !string.IsNullOrWhiteSpace(shopper.Email) ? shopper.Email! : shopper.Reference;
        var local = email.Split('@')[0];
        _logger.LogInformation("Creating Maxio customer for shopper");
        try
        {
            var created = await CallAsync(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                        LastName = "Shopper",
                        Email = email,
                        Reference = shopper.Reference,
                    },
                },
            }, cancellationToken: ct));
            if (created.Customer?.Id is { } newId) return newId;
        }
        catch (SubscriptionException e)
        {
            // refused (e.g. a concurrent create won) or dropped: settle by reading what the provider holds
            var settled = await FindCustomerAsync(shopper.Reference, ct);
            if (settled?.Id is { } sid) return sid;
            throw new SubscriptionException(e.StatusCode, e.Message, e.ProviderStatus, e);
        }
        throw new SubscriptionException(502, "The billing provider returned an unreadable customer.");
    }

    private async Task<List<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await CallAsync(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        return list.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await CallAsync(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new SubscriptionException(502, "The billing provider returned an unreadable subscription.");
    }

    private async Task<Subscription> RequireOwnedAsync(ShopperIdentity shopper, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(shopper.Reference, ct);
        if (customer?.Id is { } cid)
        {
            var owned = (await ListSubscriptionsAsync(cid, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null) return owned;
        }
        throw new SubscriptionException(404, "Subscription not found.");
    }

    // ---------- settle-by-read write wrapper ----------

    private async Task<Subscription> WriteAsync(string what, Func<Task<Subscription?>> write, Func<Task<Subscription?>> settle)
    {
        SubscriptionException failure;
        try
        {
            var result = await CallAsync(write);
            if (result is not null) return result;
            failure = new SubscriptionException(502, "The billing provider returned an unreadable subscription.");
        }
        catch (SubscriptionException e)
        {
            failure = e;
        }

        // Refused, dropped or unreadable: the user may already hold what they asked for. Read, and answer with it.
        try
        {
            var settled = await settle();
            if (settled is not null)
            {
                _logger.LogInformation("{What}: settled by read after provider status {Status}", what, failure.ProviderStatus);
                return settled;
            }
        }
        catch (SubscriptionException e)
        {
            _logger.LogError(e, "{What}: outcome could not be settled", what);
            throw new SubscriptionException(503, $"Could not confirm the outcome of the request to {what}; check your subscriptions and retry.", inner: failure);
        }
        _logger.LogWarning("{What} refused by provider (status {Status}): {Message}", what, failure.ProviderStatus, failure.Message);
        throw failure;
    }

    private async Task<T> CallAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkException ex)
        {
            // connection failures, timeouts, missing credentials: nothing usable answered
            _logger.LogWarning(ex, "Billing provider call failed: {Type}", ex.GetType().Name);
            throw new SubscriptionException(ex is AuthSchemeException ? 502 : 503, "The billing provider is unavailable.", inner: ex);
        }
    }

    private SubscriptionException Translate(ApiException ex)
    {
        var detail = DetailOf(ex);
        _logger.LogWarning("Billing provider answered {Status}: {Detail}", (int)ex.StatusCode, detail);
        var status = (int)ex.StatusCode;
        int mapped = status switch
        {
            401 or 403 => 502,                  // our credentials: the caller can't fix it
            429 => 503,                         // our quota
            404 => 404,
            >= 400 and < 500 => 422,            // provider refused the caller's request
            _ => 502,                           // 5xx or unreadable 2xx: unknown
        };
        var message = mapped == 422 && !string.IsNullOrEmpty(detail) ? detail : mapped switch
        {
            404 => "Not found.",
            422 => "The billing provider refused the request.",
            503 => "The billing provider is temporarily unavailable.",
            _ => "The billing provider failed to process the request.",
        };
        return new SubscriptionException(mapped, message, ex.StatusCode, ex);
    }

    private static string? DetailOf(ApiException ex)
    {
        try
        {
            switch (ex)
            {
                case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var l):
                    return string.Join("; ", l.Errors);
                case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var l):
                    return string.Join("; ", l.Errors);
                case ApiException<RawError> e:
                    return Truncate(e.Error.ReadAsString());
            }
        }
        catch (Exception) { /* detail is best effort */ }
        return null;
    }

    private static string? Truncate(string? s) => s is { Length: > 300 } ? s[..300] : s;

    // ---------- helpers ----------

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private static string? HandleOf(Subscription s) => s.Product?.Handle;

    private static bool IsCanceled(Subscription s) => s.State is not null && s.State == SubscriptionState.Canceled;

    private static bool IsTerminal(Subscription s) => s.State is not null &&
        (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired ||
         s.State == SubscriptionState.FailedToCreate || s.State == SubscriptionState.TrialEnded);

    private static Subscription? FindHeld(IEnumerable<Subscription> subs, string planHandle) =>
        subs.FirstOrDefault(s => !IsTerminal(s) &&
            string.Equals(HandleOf(s), planHandle, StringComparison.OrdinalIgnoreCase));

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        Price = (s.ProductPriceInCents ?? s.Product?.PriceInCents) / 100m,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };
}
