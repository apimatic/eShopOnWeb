using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Subscriptions;

/// <summary>
/// Maxio Advanced Billing implementation. Maxio is the system of record: nothing is stored locally;
/// the customer <c>reference</c> is the subscriber's identity and the subscription <c>reference</c>
/// is "{customerReference}|{planHandle}", which is how repeats are recognised.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 20;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly Converge _converge;
    private readonly ILogger<MaxioSubscriptionService> _logger;
    // Maxio allows a handful of concurrent calls per site; stay inside it.
    private static readonly SemaphoreSlim s_concurrency = new(4, 4);

    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options,
        Converge converge, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _converge = converge;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        // A read: also stops if the caller hangs up.
        using var cts = Budget(cancellationToken);
        try
        {
            return await ReadPlansAsync(cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex, "list plans");
        }
    }

    public async Task<SubscriptionInfo> SubscribeAsync(SubscriberIdentity subscriber, string planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailureKind.InvalidRequest, "planHandle is required.");

        // A write: runs on the budget alone so a caller hanging up cannot cut a write Maxio is carrying out;
        // its retry then finds the record.
        using var cts = Budget(CancellationToken.None);
        var ct = cts.Token;
        try
        {
            var plans = await ReadPlansAsync(ct);
            var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
            if (plan is null)
                throw new SubscriptionException(SubscriptionFailureKind.InvalidRequest,
                    $"'{planHandle}' is not an available subscription plan.");

            var customer = await _converge.Once(
                "customer:" + subscriber.Reference,
                c => FindCustomerAsync(subscriber.Reference, c),
                c => CreateCustomerAsync(subscriber, c),
                ct);

            var customerId = customer.Id ?? throw new SubscriptionException(
                SubscriptionFailureKind.Unavailable, "Billing returned a customer without an id.");
            var subscriptionKey = SubscriptionKey(subscriber.Reference, plan.Handle);

            var subscription = await _converge.Once(
                "subscription:" + subscriptionKey,
                c => FindLiveSubscriptionAsync(customerId, subscriptionKey, c),
                c => CreateSubscriptionAsync(subscriber.Reference, plan.Handle, subscriptionKey, c),
                ct);

            _logger.LogInformation("Subscription {SubscriptionId} for plan {Plan} settled for user {User}",
                subscription.Id, plan.Handle, subscriber.Reference);
            return Map(subscription);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex, $"subscribe to {planHandle} as {subscriber.Reference}");
        }
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(SubscriberIdentity subscriber,
        CancellationToken cancellationToken)
    {
        using var cts = Budget(cancellationToken);
        try
        {
            var customer = await FindCustomerAsync(subscriber.Reference, cts.Token);
            if (customer?.Id is not int customerId) return [];

            var subscriptions = await ListSubscriptionsRawAsync(customerId, cts.Token);
            return subscriptions.Select(Map).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex, $"list subscriptions for {subscriber.Reference}");
        }
    }

    // ---- Maxio calls -------------------------------------------------------------------------

    private async Task<IReadOnlyList<SubscriptionPlan>> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await Throttled(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct), ct);

            foreach (var item in response)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle)) continue;
                plans.Add(new SubscriptionPlan(
                    p.Handle, p.Name ?? p.Handle, p.Description,
                    p.PriceInCents ?? 0, (int)(p.Interval ?? 1), p.IntervalUnit?.Value ?? "month"));
            }

            if (response.Count < PerPage) return plans;
        }

        // Cut short at the page cap: the list cannot be confirmed complete, so fail closed.
        throw new SubscriptionException(SubscriptionFailureKind.Unavailable,
            "The plan list is too long to read completely.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await Throttled(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), ct);
            var customer = response.Customer;
            return string.Equals(customer.Reference, reference, StringComparison.OrdinalIgnoreCase) ? customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ResponseDeserializationException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(SubscriberIdentity subscriber, CancellationToken ct)
    {
        var response = await Throttled(() => _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = subscriber.FirstName,
                        LastName = subscriber.LastName,
                        Email = subscriber.Email,
                        Reference = subscriber.Reference,
                    }
                }
            }, NoRetry, ct), ct);
        return response.Customer;
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsRawAsync(int customerId, CancellationToken ct)
    {
        var response = await Throttled(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct), ct);
        return response.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription?> FindLiveSubscriptionAsync(int customerId, string key, CancellationToken ct)
    {
        var subs = await ListSubscriptionsRawAsync(customerId, ct);
        return subs.FirstOrDefault(s =>
            string.Equals(s.Reference, key, StringComparison.Ordinal)
            && s.State != SubscriptionState.Canceled
            && s.State != SubscriptionState.Expired
            && s.State != SubscriptionState.FailedToCreate);
    }

    private async Task<Subscription> CreateSubscriptionAsync(string customerReference, string planHandle,
        string key, CancellationToken ct)
    {
        var response = await Throttled(() => _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerReference = customerReference,
                        Reference = key,
                        // No card is captured: Maxio invoices the shopper instead of charging automatically.
                        PaymentCollectionMethod = CollectionMethod.Remittance,
                    }
                }
            }, NoRetry, ct), ct);
        return response.Subscription ?? throw new SubscriptionException(SubscriptionFailureKind.Unavailable,
            "Billing returned no subscription.");
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static string SubscriptionKey(string customerReference, string planHandle) =>
        customerReference + "|" + planHandle;

    private CancellationTokenSource Budget(CancellationToken caller)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(TimeSpan.FromSeconds(_options.OperationBudgetSeconds));
        return cts;
    }

    private static async Task<T> Throttled<T>(Func<Task<T>> call, CancellationToken ct)
    {
        await s_concurrency.WaitAsync(ct);
        try { return await call(); }
        finally { s_concurrency.Release(); }
    }

    private static SubscriptionInfo Map(Subscription s)
    {
        var product = s.Product;
        return new SubscriptionInfo(
            s.Id ?? 0,
            product?.Handle ?? "",
            product?.Name ?? product?.Handle ?? "",
            product?.PriceInCents ?? s.ProductPriceInCents ?? 0,
            (int)(product?.Interval ?? 1),
            product?.IntervalUnit?.Value ?? "month",
            s.State?.Value ?? "unknown",
            s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            s.CreatedAt);
    }

    /// <summary>One mapping from failure kind to outcome, used by every operation.</summary>
    private SubscriptionException Translate(Exception ex, string what)
    {
        switch (ex)
        {
            case SubscriptionException se:
                return se;

            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio response unreadable ({What}), status {Status}", what, (int)rde.StatusCode);
                return Classify(rde.StatusCode, "Billing returned a response that could not be processed.", rde);

            case ApiException api:
            {
                var detail = DescribeBody(api);
                _logger.LogWarning(api, "Maxio rejected {What}: {Status} {Detail}", what, (int)api.StatusCode, detail);
                return Classify(api.StatusCode, detail ?? $"Billing rejected the request ({(int)api.StatusCode}).", api);
            }

            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio timed out ({What})", what);
                return new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing did not answer in time.", ex);

            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable ({What})", what);
                return new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing is unreachable.", ex);

            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or not applicable ({What})", what);
                return new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing is not available.", ex);

            default:
                _logger.LogError(ex, "Unexpected failure ({What})", what);
                return new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing is not available.", ex);
        }
    }

    private static SubscriptionException Classify(HttpStatusCode status, string message, Exception inner)
    {
        var code = (int)status;
        // 401/403 are OUR credentials and 429 OUR quota: not the caller's to fix.
        if (code is 401 or 403 or 429 || code is < 400 or >= 500)
            return new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing is not available.", inner);
        return new SubscriptionException(SubscriptionFailureKind.Rejected, message, inner);
    }

    private static string? DescribeBody(ApiException ex)
    {
        try
        {
            if (ex is ApiException<CreateSubscriptionError> sub && sub.Error.TryGetErrorListResponse1(out var list))
                return string.Join("; ", list.Errors);
            if (ex is ApiException<CreateCustomerError> cust && cust.Error.TryGetCustomerErrorResponse1(out var ce))
                return JsonSerializer.Serialize(ce.Errors);
        }
        catch (Exception)
        {
            // fall through to the status-only message
        }
        return null;
    }
}
