using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The single boundary in front of the Maxio SDK: plans, subscribe, list, switch and cancel.
/// Maxio is the system of record; nothing is persisted locally.
/// </summary>
public class SubscriptionService
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 5;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> userManager,
        Converge converge, IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _userManager = userManager;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
    }

    private sealed record Caller(string UserId, string Email);

    // ---------------------------------------------------------------- public operations

    public Task<PlanList> GetPlansAsync(CancellationToken requestAborted) =>
        Guard("plans", async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            cts.CancelAfter(ReadBudget);
            return await ReadPlansAsync(cts.Token);
        });

    public Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal principal, string? planHandle, CancellationToken requestAborted) =>
        Guard("subscribe", async () =>
        {
            RequireHandle(planHandle);
            var caller = await ResolveCallerAsync(principal);
            // A write runs on the call budget alone: a caller hanging up must not cut a write already in flight.
            using var cts = new CancellationTokenSource(SubscribeBudget);
            var ct = cts.Token;

            await RequireOfferedPlanAsync(planHandle!, ct);

            var customer = await EnsureCustomerAsync(caller, ct);
            var customerId = customer.Id ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Subscription provider returned an unexpected response.");

            var subscription = await _converge.Once($"sub:{caller.UserId}:{planHandle}",
                find: c => FindLiveSubscriptionAsync(customerId, planHandle!, c),
                write: async c =>
                {
                    // Maxio holds a subscription reference unique, and a switched or canceled subscription keeps
                    // its reference, so each new subscription for this user+plan takes the next generation number.
                    // A concurrent writer on another instance collides on the same number and is refused, which
                    // the find that follows turns into the success.
                    var referencePrefix = $"eshop:{caller.UserId}:{planHandle}:";
                    var existing = await _client.Customers.ListCustomerSubscriptions(
                        new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                        cancellationToken: c);
                    var generation = existing.Select(x => x.Subscription?.Reference)
                        .Count(r => r is not null && r.StartsWith(referencePrefix, StringComparison.Ordinal));
                    var response = await _client.Subscriptions.CreateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    Reference = $"{referencePrefix}{generation}",
                                    // No card is captured here: the shopper is invoiced and pays by remittance.
                                    PaymentCollectionMethod = CollectionMethod.Remittance
                                }
                            }
                        }, cancellationToken: c);
                    return response.Subscription
                        ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Subscription provider returned an unexpected response.");
                }, ct);

            _logger.LogInformation("Subscribed user {UserId} to plan {Plan}: subscription {SubscriptionId} is {State}",
                caller.UserId, planHandle, subscription.Id, subscription.State?.Value);
            return ToDto(subscription);
        });

    public Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(ClaimsPrincipal principal, CancellationToken requestAborted) =>
        Guard("my-subscriptions", async () =>
        {
            var caller = await ResolveCallerAsync(principal);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            cts.CancelAfter(ReadBudget);
            var customer = await FindCustomerAsync(caller.UserId, cts.Token);
            if (customer?.Id is not int customerId)
                return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();

            var subs = await _client.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cts.Token);
            return subs.Select(s => s.Subscription).OfType<Subscription>().Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal principal, int subscriptionId, string? newPlanHandle, CancellationToken requestAborted) =>
        Guard("switch", async () =>
        {
            RequireHandle(newPlanHandle);
            var caller = await ResolveCallerAsync(principal);
            using var cts = new CancellationTokenSource(WriteBudget);
            var ct = cts.Token;

            await RequireOfferedPlanAsync(newPlanHandle!, ct);
            var current = await ReadOwnedAsync(caller, subscriptionId, ct);
            if (!IsLive(current) && !OnPlan(current, newPlanHandle!))
                throw new SubscriptionException(HttpStatusCode.Conflict, "The subscription is not active.");

            var result = await _converge.Once($"switch:{subscriptionId}:{newPlanHandle}",
                find: async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s is not null && OnPlan(s, newPlanHandle!) && IsLive(s) ? s : null;
                },
                write: async c =>
                {
                    var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = newPlanHandle }
                            }
                        }, cancellationToken: c);
                    return response.Subscription
                        ?? await ReadSubscriptionAsync(subscriptionId, c)
                        ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Subscription provider returned an unexpected response.");
                }, ct);

            _logger.LogInformation("User {UserId} switched subscription {SubscriptionId} to plan {Plan}", caller.UserId, subscriptionId, newPlanHandle);
            return ToDto(result);
        });

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal principal, int subscriptionId, CancellationToken requestAborted) =>
        Guard("cancel", async () =>
        {
            var caller = await ResolveCallerAsync(principal);
            using var cts = new CancellationTokenSource(WriteBudget);
            var ct = cts.Token;

            await ReadOwnedAsync(caller, subscriptionId, ct);

            var result = await _converge.Once($"cancel:{subscriptionId}",
                find: async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s is not null && s.State == SubscriptionState.Canceled ? s : null;
                },
                write: async c =>
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: c);
                    return response.Subscription
                        ?? await ReadSubscriptionAsync(subscriptionId, c)
                        ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Subscription provider returned an unexpected response.");
                }, ct);

            _logger.LogInformation("User {UserId} canceled subscription {SubscriptionId}; state {State}", caller.UserId, subscriptionId, result.State?.Value);
            return ToDto(result);
        });

    // ---------------------------------------------------------------- helpers

    private static void RequireHandle(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "A plan handle is required.");
    }

    private async Task<Caller> ResolveCallerAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await _userManager.FindByNameAsync(name);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionException(HttpStatusCode.Unauthorized, "Unknown user.");
        return new Caller(user.Id, user.Email);
    }

    private async Task<PlanList> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = PlansPerPage
                }, cancellationToken: ct);

            plans.AddRange(items.Select(i => i.Product)
                .Where(p => p is { Handle: not null, ArchivedAt: null })
                .Select(p => new PlanDto
                {
                    Handle = p!.Handle!,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Price = p.PriceInCents is long c ? c / 100m : null,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value
                }));

            if (items.Count < PlansPerPage) break;
            if (page == MaxPlanPages) truncated = true;
        }
        return new PlanList { Plans = plans, Truncated = truncated };
    }

    /// <summary>The handle a caller supplies must be one of the plans this app offers.</summary>
    private async Task RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var list = await ReadPlansAsync(ct);
        if (list.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) return;
        if (list.Truncated)
            throw new SubscriptionException(HttpStatusCode.ServiceUnavailable, "The plan list is temporarily unavailable.");
        throw new SubscriptionException(HttpStatusCode.BadRequest, "Unknown plan.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            var customer = response.Customer;
            return customer is not null && customer.Reference == reference ? customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<Customer> EnsureCustomerAsync(Caller caller, CancellationToken ct) =>
        _converge.Once($"cust:{caller.UserId}",
            find: c => FindCustomerAsync(caller.UserId, c),
            write: async c =>
            {
                var local = caller.Email.Split('@')[0];
                var response = await _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                                LastName = "Shopper",
                                Email = caller.Email,
                                Reference = caller.UserId
                            }
                        }
                    }, cancellationToken: c);
                return response.Customer
                    ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Subscription provider returned an unexpected response.");
            }, ct);

    private async Task<Subscription?> FindLiveSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return subs.Select(s => s.Subscription).OfType<Subscription>()
            .FirstOrDefault(s => OnPlan(s, planHandle) && IsLive(s));
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Reads a subscription and proves it belongs to the caller; anything else answers as not found.</summary>
    private async Task<Subscription> ReadOwnedAsync(Caller caller, int subscriptionId, CancellationToken ct)
    {
        var s = await ReadSubscriptionAsync(subscriptionId, ct);
        if (s is null || s.Customer?.Reference != caller.UserId)
            throw new SubscriptionException(HttpStatusCode.NotFound, "Subscription not found.");
        return s;
    }

    private static bool OnPlan(Subscription s, string handle) =>
        string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private static bool IsLive(Subscription s) =>
        s.State is not null && s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate;

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        Price = (s.ProductPriceInCents ?? s.Product?.PriceInCents) is long c ? c / 100m : null,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt
    };

    /// <summary>Maxio's own validation messages for a refused write (field messages, no request body). Log-only.</summary>
    private static string DescribeRefusal(ApiException ex)
    {
        ErrorListResponseModel? list = null;
        switch (ex)
        {
            case ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e: e.Error.TryGetErrorListResponseModel(out list); break;
            case ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> e: e.Error.TryGetErrorListResponseModel(out list); break;
        }
        return list is null ? "-" : string.Join("; ", list.Errors);
    }

    /// <summary>One catch ladder: every SDK failure becomes a caller-safe <see cref="SubscriptionException"/>.</summary>
    private async Task<T> Guard<T>(string operation, Func<Task<T>> body)
    {
        try
        {
            return await body();
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (ApiException ex) // typed Case A/B errors and ResponseDeserializationException alike
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning("Maxio {Operation} failed with HTTP {Status} ({Kind}): {Detail}", operation, status, ex.GetType().Name, DescribeRefusal(ex));
            throw ex switch
            {
                ResponseDeserializationException when status is >= 200 and < 300 =>
                    new SubscriptionException(HttpStatusCode.BadGateway, "Subscription provider returned an unexpected response.", ex),
                _ when status == 404 => new SubscriptionException(HttpStatusCode.NotFound, "Not found.", ex),
                _ when status is 401 or 403 => new SubscriptionException(HttpStatusCode.BadGateway, "Subscription provider unavailable.", ex),
                _ when status == 429 => new SubscriptionException(HttpStatusCode.ServiceUnavailable, "Subscription provider is busy, try again shortly.", ex),
                _ when status is >= 400 and < 500 => new SubscriptionException(HttpStatusCode.UnprocessableEntity, "The subscription provider refused the request.", ex),
                _ => new SubscriptionException(HttpStatusCode.BadGateway, "Subscription provider error.", ex)
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} timed out", operation);
            throw new SubscriptionException(HttpStatusCode.GatewayTimeout, "Subscription provider timed out.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} unreachable", operation);
            throw new SubscriptionException(HttpStatusCode.BadGateway, "Subscription provider unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} credentials missing or unusable", operation);
            throw new SubscriptionException(HttpStatusCode.BadGateway, "Subscription provider unavailable.", ex);
        }
        catch (OperationCanceledException ex)
        {
            // Our own call budget elapsed (the caller's abort needs no answer).
            _logger.LogError("Maxio {Operation} exceeded its call budget", operation);
            throw new SubscriptionException(HttpStatusCode.GatewayTimeout, "Subscription provider timed out.", ex);
        }
    }
}
