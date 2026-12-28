using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<SubscriptionPlansResult> ListPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string? email, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// The one boundary to Maxio. Maxio is the system of record: nothing is stored locally; every repeat is
/// settled against Maxio's own records through <see cref="Converge"/>.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 50;

    // Subscriptions in these states count as "held" by the shopper.
    private static readonly HashSet<string> HeldStates = new[]
    {
        SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue,
        SubscriptionState.SoftFailure, SubscriptionState.Pending, SubscriptionState.Assessing,
        SubscriptionState.AwaitingSignup,
    }.Select(s => s.Value).ToHashSet();

    // Writes are sent once by the SDK; recovery is owned by Converge.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
        MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var method);
        _collectionMethod = method;
    }

    private readonly MaxioAdvancedBilling.Models.Enums.CollectionMethod? _collectionMethod;

    public Task<SubscriptionPlansResult> ListPlansAsync(CancellationToken ct) =>
        Run(async token =>
        {
            var (products, truncated) = await ReadProductsAsync(token);
            return new SubscriptionPlansResult
            {
                Plans = products.Select(ToPlan).ToList(),
                IsTruncated = truncated,
            };
        }, write: false, ct);

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct) =>
        Run<IReadOnlyList<SubscriptionDto>>(async token =>
        {
            var customer = await FindCustomerAsync(userName, token);
            if (customer?.Id is not int customerId) return Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptionsAsync(customerId, token);
            return subs.Select(ToDto).ToList();
        }, write: false, ct);

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? email, string planHandle, CancellationToken ct) =>
        Run(async token =>
        {
            await RequireLegalPlanAsync(planHandle, token);

            var customer = await _converge.Once("customer:" + userName,
                t => FindCustomerAsync(userName, t),
                async t => (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = FirstNameFrom(userName, email),
                            LastName = "Shopper",
                            Email = string.IsNullOrWhiteSpace(email) ? userName : email,
                            Reference = userName,
                        },
                    },
                }, NoRetry, t)).Customer,
                token);
            var customerId = customer.Id ?? throw new SubscriptionServiceException(HttpStatusCode.BadGateway, "Billing returned a customer without an id.");

            var subscription = await _converge.Once("subscription:" + userName + ":" + planHandle,
                async t => (await ListSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => IsHeld(s) && Same(s.Product?.Handle, planHandle)),
                async t => (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerReference = userName,
                            Reference = $"{userName}|{planHandle}",
                            PaymentCollectionMethod = _collectionMethod,
                        },
                    },
                }, NoRetry, t)).Subscription
                    ?? throw new SubscriptionServiceException(HttpStatusCode.BadGateway, "Billing returned no subscription."),
                token);

            _logger.LogInformation("Subscribed customer {CustomerId} to {Plan}: subscription {SubscriptionId} ({State})",
                customerId, planHandle, subscription.Id, subscription.State?.Value);
            return ToDto(subscription);
        }, write: true, ct);

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run(async token =>
        {
            await RequireOwnedAsync(userName, subscriptionId, token);
            await RequireLegalPlanAsync(planHandle, token);

            var subscription = await _converge.Once("switch:" + subscriptionId,
                async t =>
                {
                    var current = (await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t)).Subscription;
                    return current is not null && Same(current.Product?.Handle, planHandle) ? current : null;
                },
                async t => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                    },
                }, NoRetry, t)).Subscription
                    ?? throw new SubscriptionServiceException(HttpStatusCode.BadGateway, "Billing returned no subscription."),
                token);

            _logger.LogInformation("Subscription {SubscriptionId} is on plan {Plan}", subscriptionId, planHandle);
            return ToDto(subscription);
        }, write: true, ct);

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Run(async token =>
        {
            await RequireOwnedAsync(userName, subscriptionId, token);

            var subscription = await _converge.Once("cancel:" + subscriptionId,
                async t =>
                {
                    var current = (await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t)).Subscription;
                    return current is not null && current.State == SubscriptionState.Canceled ? current : null;
                },
                async t => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                }, cancellationToken: t)).Subscription
                    ?? throw new SubscriptionServiceException(HttpStatusCode.BadGateway, "Billing returned no subscription."),
                token);

            _logger.LogInformation("Subscription {SubscriptionId} is {State}", subscriptionId, subscription.State?.Value);
            return ToDto(subscription);
        }, write: true, ct);

    // ---- reads -----------------------------------------------------------------------------------------------

    private async Task<(List<Product> Products, bool Truncated)> ReadProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p is { ArchivedAt: null })!);
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    /// <summary>The plan handle must be one the configured family offers; a cut-short list never judges a handle illegal.</summary>
    private async Task RequireLegalPlanAsync(string planHandle, CancellationToken ct)
    {
        var (products, truncated) = await ReadProductsAsync(ct);
        if (products.Any(p => Same(p.Handle, planHandle))) return;
        if (truncated)
            throw new SubscriptionServiceException(HttpStatusCode.ServiceUnavailable, "The plan list could not be fully read; try again.");
        throw new SubscriptionServiceException(HttpStatusCode.BadRequest, $"'{planHandle}' is not an available plan.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var customer = (await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
            return customer is not null && customer.Reference == reference ? customer : null;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<List<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return items.Select(i => i.Subscription).Where(s => s is not null).ToList()!;
    }

    /// <summary>Switch/cancel only touch the caller's own subscriptions; anything else is a 404 (ids do not leak).</summary>
    private async Task RequireOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(userName, ct);
        if (customer?.Id is int customerId
            && (await ListSubscriptionsAsync(customerId, ct)).Any(s => s.Id == subscriptionId))
            return;
        throw new SubscriptionServiceException(HttpStatusCode.NotFound, "Subscription not found.");
    }

    // ---- boundary: total budget + one failure ladder ----------------------------------------------------------

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> call, bool write, CancellationToken requestAborted)
    {
        // A write runs on the budget alone: a caller hanging up must not cut a write Maxio may be carrying out.
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(_settings.CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (SubscriptionServiceException)
        {
            throw;
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested && !write)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new SubscriptionServiceException(HttpStatusCode.GatewayTimeout, "Billing did not answer in time.", ex);
        }
        catch (ApiException ex)
        {
            var code = (int)ex.StatusCode;
            _logger.LogWarning(ex, "Maxio answered {Status} for {Method}", code, ex.Method);
            throw code switch
            {
                401 or 403 => new SubscriptionServiceException(HttpStatusCode.BadGateway, "Billing is unavailable.", ex),
                429 => new SubscriptionServiceException(HttpStatusCode.ServiceUnavailable, "Billing is busy; try again.", ex),
                404 => new SubscriptionServiceException(HttpStatusCode.NotFound, "Not found in billing.", ex),
                422 => new SubscriptionServiceException((HttpStatusCode)422, DescribeRefusal(ex), ex),
                >= 400 and < 500 => new SubscriptionServiceException(HttpStatusCode.BadRequest, "Billing rejected the request.", ex),
                _ => new SubscriptionServiceException(HttpStatusCode.BadGateway, "Billing returned an error.", ex),
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio timed out");
            throw new SubscriptionServiceException(HttpStatusCode.GatewayTimeout, "Billing did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable");
            throw new SubscriptionServiceException(HttpStatusCode.BadGateway, "Billing is unreachable.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio call failed");
            throw new SubscriptionServiceException(HttpStatusCode.BadGateway, "Billing is unavailable.", ex);
        }
    }

    private static string DescribeRefusal(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e
                when e.Error.TryGetErrorListResponseModel(out var l):
                return string.Join("; ", l.Errors);
            case ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> e
                when e.Error.TryGetErrorListResponseModel(out var l):
                return string.Join("; ", l.Errors);
            default:
                return "Billing rejected the request.";
        }
    }

    // ---- mapping ---------------------------------------------------------------------------------------------

    private static bool IsHeld(Subscription s) => s.State is not null && HeldStates.Contains(s.State.Value);

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal);

    private static string FirstNameFrom(string userName, string? email)
    {
        var source = string.IsNullOrWhiteSpace(email) ? userName : email;
        var local = source.Split('@')[0];
        return string.IsNullOrWhiteSpace(local) ? "Shopper" : local;
    }

    private static SubscriptionPlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.Product?.PriceInCents ?? 0,
        Price = (s.Product?.PriceInCents ?? 0) / 100m,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        State = s.State?.Value,
        IsActive = IsHeld(s),
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };
}
