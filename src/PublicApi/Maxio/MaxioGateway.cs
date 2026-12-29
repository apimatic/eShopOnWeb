using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The only class that talks to the Maxio SDK. Every failure leaves as a <see cref="MaxioException"/>
/// carrying a caller-safe message. Reads keep the client's retries; writes are sent exactly once.
/// </summary>
public class MaxioGateway
{
    private const int PlansPerPage = 200;
    private const int PlansMaxPages = 10;

    // One call (all its attempts) must finish within this budget.
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(20);

    // Every write passes this: the SDK never resends a write.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioGateway> _logger;

    public string ProductFamilyHandle { get; }

    public MaxioGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioGateway> logger)
    {
        _client = client;
        _logger = logger;
        ProductFamilyHandle = settings.Value.ProductFamilyHandle!.Trim();
    }

    // ---------------------------------------------------------------- reads

    /// <summary>Non-archived plans of the configured family. Truncated = the page cap cut the list short.</summary>
    public Task<(IReadOnlyList<Product> Plans, bool Truncated)> ListOfferedPlans(CancellationToken ct) =>
        Read(async token =>
        {
            var plans = new List<Product>();
            for (var page = 1; page <= PlansMaxPages; page++)
            {
                var items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + ProductFamilyHandle,
                        Page = page,
                        PerPage = PlansPerPage,
                    }, cancellationToken: token);
                plans.AddRange(items.Select(i => i.Product).Where(p => p is { ArchivedAt: null }).Select(p => p!));
                if (items.Count < PlansPerPage)
                    return ((IReadOnlyList<Product>)plans, false);
            }
            return ((IReadOnlyList<Product>)plans, true);
        }, "list plans", ct);

    public Task<Customer?> FindCustomer(string reference, CancellationToken ct) =>
        Read<Customer?>(async token =>
        {
            try
            {
                var r = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: token);
                return r.Customer;
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, "find customer", ct);

    public Task<IReadOnlyList<Subscription>> ListCustomerSubscriptions(int customerId, CancellationToken ct) =>
        Read<IReadOnlyList<Subscription>>(async token =>
        {
            var items = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: token);
            return items.Select(i => i.Subscription).Where(s => s is not null).Select(s => s!).ToList();
        }, "list customer subscriptions", ct);

    public Task<Subscription?> ReadSubscription(int subscriptionId, CancellationToken ct) =>
        Read<Subscription?>(async token =>
        {
            try
            {
                var r = await _client.Subscriptions.ReadSubscription(
                    new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: token);
                return r.Subscription;
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, "read subscription", ct);

    // --------------------------------------------------------------- writes
    // Writes run on the call budget only: a client hang-up must not cut a write after Maxio may have acted.

    public Task<Customer> CreateCustomer(string reference, string firstName, string lastName, string email) =>
        Write("create customer", async token =>
        {
            var r = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = email,
                        Reference = reference,
                    },
                },
            }, SendOnce, token);
            return r.Customer ?? throw new MaxioException(MaxioFailure.UnknownOutcome, "Maxio returned no customer.");
        });

    public Task<Subscription> CreateSubscription(int customerId, string productHandle) =>
        Write("create subscription", async token =>
        {
            var r = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = productHandle,
                        CustomerId = customerId,
                        // No card is captured at signup: invoices are issued and paid out-of-band
                        // (Maxio rule createSubscription.40). With "automatic" Maxio refuses a paid plan
                        // that has no payment method on file.
                        PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                    },
                },
            }, SendOnce, token);
            return r.Subscription ?? throw new MaxioException(MaxioFailure.UnknownOutcome, "Maxio returned no subscription.");
        });

    public Task<Subscription> MigrateSubscription(int subscriptionId, string productHandle) =>
        Write("switch plan", async token =>
        {
            var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = subscriptionId,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = productHandle },
                },
            }, SendOnce, token);
            return r.Subscription ?? throw new MaxioException(MaxioFailure.UnknownOutcome, "Maxio returned no subscription.");
        });

    public Task<Subscription> CancelSubscription(int subscriptionId) =>
        Write("cancel subscription", async token =>
        {
            var r = await _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, token);
            return r.Subscription ?? throw new MaxioException(MaxioFailure.UnknownOutcome, "Maxio returned no subscription.");
        });

    // -------------------------------------------------------------- plumbing

    private async Task<T> Read<T>(Func<CancellationToken, Task<T>> call, string what, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (Exception ex) when (ex is not MaxioException && !requestAborted.IsCancellationRequested)
        {
            throw Translate(ex, what, isWrite: false);
        }
    }

    private async Task<T> Write<T>(string what, Func<CancellationToken, Task<T>> call)
    {
        using var cts = new CancellationTokenSource(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (Exception ex) when (ex is not MaxioException)
        {
            throw Translate(ex, what, isWrite: true);
        }
    }

    private MaxioException Translate(Exception ex, string what, bool isWrite)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde when (int)rde.StatusCode is >= 200 and < 300:
                // Maxio answered 2xx but the result is unreadable: the write may have taken effect.
                _logger.LogError(ex, "Maxio {Operation}: unreadable success response", what);
                return new MaxioException(isWrite ? MaxioFailure.UnknownOutcome : MaxioFailure.Unavailable,
                    "Maxio returned a response that could not be processed.", ex, (int)rde.StatusCode);

            case ApiException api:
            {
                var status = (int)api.StatusCode;
                if (status is 401 or 403 or 429 || status >= 500)
                {
                    _logger.LogError(ex, "Maxio {Operation}: HTTP {Status}", what, status);
                    return new MaxioException(MaxioFailure.Unavailable, "Billing service is temporarily unavailable.", ex, status);
                }
                if (status == 404)
                    return new MaxioException(MaxioFailure.NotFound, "Not found.", ex, status);

                var detail = Detail(api);
                _logger.LogWarning("Maxio {Operation} refused: HTTP {Status} {Detail}", what, status, detail);
                return new MaxioException(MaxioFailure.Refused, detail, ex, status);
            }

            case SdkTimeoutException:
            case OperationCanceledException: // our own call budget (the caller's abort was filtered out)
                _logger.LogError(ex, "Maxio {Operation}: timed out", what);
                return new MaxioException(isWrite ? MaxioFailure.UnknownOutcome : MaxioFailure.Timeout,
                    isWrite ? "The billing service did not answer; the outcome is unknown." : "The billing service timed out.", ex);

            case SdkConnectionException:
                _logger.LogError(ex, "Maxio {Operation}: connection failure", what);
                return new MaxioException(isWrite ? MaxioFailure.UnknownOutcome : MaxioFailure.Unavailable,
                    isWrite ? "The billing service connection dropped; the outcome is unknown." : "The billing service is unreachable.", ex);

            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {Operation}: credentials missing or unusable", what);
                return new MaxioException(MaxioFailure.Unavailable, "Billing service is temporarily unavailable.", ex);

            default:
                _logger.LogError(ex, "Maxio {Operation}: unexpected failure", what);
                return new MaxioException(MaxioFailure.Unavailable, "Billing service is temporarily unavailable.", ex);
        }
    }

    // Typed 422 bodies carry readable messages; everything else gets a generic caller-safe text.
    private static string Detail(ApiException ex)
    {
        IReadOnlyList<string>? errors = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> a when a.Error.TryGetErrorListResponseModel(out var m):
                errors = m.Errors; break;
            case ApiException<MigrateSubscriptionProductError> a when a.Error.TryGetErrorListResponseModel(out var m):
                errors = m.Errors; break;
        }
        return errors is { Count: > 0 }
            ? "Billing refused the request: " + string.Join("; ", errors)
            : $"Billing refused the request (HTTP {(int)ex.StatusCode}).";
    }
}
