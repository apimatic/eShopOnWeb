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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The caller, as resolved from the JWT: stable id (customer reference) + contact email.</summary>
public record BillingUser(string Id, string Email);

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(BillingUser user, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(BillingUser user, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(BillingUser user, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(BillingUser user, int subscriptionId, CancellationToken ct);
}

/// <summary>Fronts every Maxio SDK call: call budget, no SDK write retries, failure translation, repeat convergence.</summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 100;
    private const int MaxPlanPages = 20;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---- plans -------------------------------------------------------------------------------------------

    public Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct) =>
        Bounded(ReadPlansAsync, ct, linkCaller: true);

    private async Task<IReadOnlyList<SubscriptionPlanDto>> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlanDto>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new SubscriptionPlanDto(p.Handle, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.ToString()));
            }

            if (items.Count < PlanPageSize) return plans;
        }

        // Fail closed: never answer with a truncated plan list.
        throw new BillingException(BillingFailure.Unavailable, "The plan list is too large to be served completely.");
    }

    private async Task RequirePlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(BillingFailure.BadRequest, "planHandle is required.");
        var plans = await ReadPlansAsync(ct);
        if (!plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            throw new BillingException(BillingFailure.BadRequest, $"Unknown plan '{planHandle}'.");
    }

    // ---- subscribe ---------------------------------------------------------------------------------------

    public Task<SubscriptionDto> SubscribeAsync(BillingUser user, string planHandle, CancellationToken ct) =>
        Bounded(async token =>
        {
            await RequirePlanAsync(planHandle, token);

            var customer = await _converge.Once($"customer:{user.Id}",
                t => FindCustomerAsync(user.Id, t),
                t => CreateCustomerAsync(user, t), token);
            var customerId = customer.Customer?.Id
                ?? throw new BillingException(BillingFailure.Unavailable, "Billing customer could not be resolved.");

            var held = await _converge.Once($"subscribe:{user.Id}:{planHandle}",
                async t => (await FindSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => IsLive(s) && HasPlan(s, planHandle)),
                async t => (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var method) ? method : null,
                        },
                    },
                }, NoRetry, t)).Subscription!,
                token);

            _logger.LogInformation("Subscribe user {UserId} plan {Plan} -> subscription {SubscriptionId}", user.Id, planHandle, held.Id);
            return ToDto(held);
        }, ct, linkCaller: false);

    // ---- read --------------------------------------------------------------------------------------------

    public Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(BillingUser user, CancellationToken ct) =>
        Bounded<IReadOnlyList<SubscriptionDto>>(async token =>
        {
            var customer = await FindCustomerAsync(user.Id, token);
            if (customer?.Customer?.Id is not int customerId) return Array.Empty<SubscriptionDto>();
            return (await FindSubscriptionsAsync(customerId, token)).Select(ToDto).ToList();
        }, ct, linkCaller: true);

    // ---- switch ------------------------------------------------------------------------------------------

    public Task<SubscriptionDto> SwitchAsync(BillingUser user, int subscriptionId, string planHandle, CancellationToken ct) =>
        Bounded(async token =>
        {
            await RequirePlanAsync(planHandle, token);
            var customerId = await RequireOwnedAsync(user, subscriptionId, token);

            var result = await _converge.Once($"switch:{user.Id}:{subscriptionId}:{planHandle}",
                async t => (await FindSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => s.Id == subscriptionId && IsLive(s) && HasPlan(s, planHandle)),
                async t => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                    },
                }, NoRetry, t)).Subscription!,
                token);

            _logger.LogInformation("Switch user {UserId} subscription {SubscriptionId} -> plan {Plan}", user.Id, subscriptionId, planHandle);
            return ToDto(result);
        }, ct, linkCaller: false);

    // ---- cancel ------------------------------------------------------------------------------------------

    public Task<SubscriptionDto> CancelAsync(BillingUser user, int subscriptionId, CancellationToken ct) =>
        Bounded(async token =>
        {
            var customerId = await RequireOwnedAsync(user, subscriptionId, token);

            var result = await _converge.Once($"cancel:{user.Id}:{subscriptionId}",
                async t => (await FindSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => s.Id == subscriptionId && s.State == SubscriptionState.Canceled),
                async t => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                }, NoRetry, t)).Subscription!,
                token);

            _logger.LogInformation("Cancel user {UserId} subscription {SubscriptionId}", user.Id, subscriptionId);
            return ToDto(result);
        }, ct, linkCaller: false);

    // ---- helpers -----------------------------------------------------------------------------------------

    /// <summary>The id must be one the caller's own customer holds; otherwise 404 (same answer as "does not exist").</summary>
    private async Task<int> RequireOwnedAsync(BillingUser user, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(user.Id, ct);
        if (customer?.Customer?.Id is int customerId)
        {
            var owned = await FindSubscriptionsAsync(customerId, ct);
            if (owned.Any(s => s.Id == subscriptionId)) return customerId;
        }
        _logger.LogWarning("User {UserId} asked for subscription {SubscriptionId} they do not hold", user.Id, subscriptionId);
        throw new BillingException(BillingFailure.NotFound, "Subscription not found.");
    }

    /// <summary>Customer standing for this user, or null if Maxio has none (HTTP 404). Any other failure propagates.</summary>
    private async Task<CustomerResponse?> FindCustomerAsync(string userId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userId }, cancellationToken: ct);
            return response.Customer?.Id is null ? null : response;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<CustomerResponse> CreateCustomerAsync(BillingUser user, CancellationToken ct)
    {
        var local = user.Email.Split('@')[0];
        return _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                    LastName = "eShopOnWeb",
                    Email = user.Email,
                    Reference = user.Id,
                },
            },
        }, NoRetry, ct);
    }

    private async Task<List<Subscription>> FindSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s is not null && s.Id is not null).Select(s => s!).ToList();
    }

    private static bool IsLive(Subscription s) =>
        !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate);

    private static bool HasPlan(Subscription s, string handle) =>
        string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.Product?.PriceInCents ?? s.ProductPriceInCents,
        s.State?.ToString(),
        s.NextAssessmentAt);

    /// <summary>
    /// One total budget per inbound request, shared by every SDK call in the handler. Reads also stop when the
    /// caller hangs up; writes run on the budget alone so a hang-up never cuts a write Maxio may be carrying out.
    /// All SDK failures leave here as <see cref="BillingException"/>.
    /// </summary>
    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken caller, bool linkCaller)
    {
        using var cts = linkCaller
            ? CancellationTokenSource.CreateLinkedTokenSource(caller)
            : new CancellationTokenSource();
        cts.CancelAfter(_settings.CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Rejected(ex, ex.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null);
        }
        catch (ApiException<MigrateSubscriptionProductError> ex)
        {
            throw Rejected(ex, ex.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null);
        }
        catch (ApiException ex)
        {
            throw Rejected(ex, null);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(BillingFailure.Unavailable, "Billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(BillingFailure.Unavailable, "Billing provider unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(BillingFailure.Unavailable, "Billing provider unavailable.", ex);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable, "Billing provider did not answer in time.");
        }
    }

    private BillingException Rejected(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered HTTP {Status} to {Method} {Path}", status, ex.Method, ex.RequestUri?.AbsolutePath);
        return status switch
        {
            404 => new BillingException(BillingFailure.NotFound, "Not found at the billing provider.", ex),
            401 or 403 or 429 => new BillingException(BillingFailure.Unavailable, "Billing provider unavailable.", ex),
            >= 400 and < 500 => new BillingException(BillingFailure.Rejected,
                string.IsNullOrWhiteSpace(detail) ? $"The billing provider rejected the request (HTTP {status})." : detail, ex),
            _ => new BillingException(BillingFailure.Unavailable, "Billing provider unavailable.", ex),
        };
    }
}
