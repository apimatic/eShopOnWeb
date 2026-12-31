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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Models = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// The only place that talks to the Maxio SDK: maps its models to the application's and its failures to
/// <see cref="BillingException"/>.
/// </summary>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;

    // Bounds a whole call, retries included.
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(20);

    // A write is sent once: a resend could create a second record.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(15) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _productFamilyHandle;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _productFamilyHandle = options.Value.ProductFamilyHandle!.Trim();
        _logger = logger;
    }

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        ReadAsync("list plans", async token =>
        {
            var plans = new List<SubscriptionPlan>();
            var truncated = false;

            for (var page = 1; ; page++)
            {
                var products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_productFamilyHandle}",
                        Page = page,
                        PerPage = PlanPageSize
                    },
                    cancellationToken: token);

                plans.AddRange(products
                    .Select(response => response.Product)
                    .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
                    .Select(product => new SubscriptionPlan(
                        product.Handle!,
                        product.Name ?? product.Handle!,
                        product.Description,
                        product.PriceInCents,
                        product.Interval,
                        product.IntervalUnit?.Value)));

                if (products.Count < PlanPageSize)
                {
                    break;
                }

                if (page == MaxPlanPages)
                {
                    truncated = true;
                    _logger.LogWarning("The plan catalog was cut off after {Pages} pages", MaxPlanPages);
                    break;
                }
            }

            return new PlanCatalog(plans.OrderBy(p => p.PriceInCents).ToList(), truncated);
        }, cancellationToken);

    public Task<int?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken) =>
        ReadAsync<int?>("look up customer", async token =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = customerReference },
                    cancellationToken: token);
                return response.Customer.Id ?? throw MissingData("look up customer");
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, cancellationToken);

    public Task<int> CreateCustomerAsync(Shopper shopper) =>
        WriteAsync("create customer", async token =>
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new Models.CreateCustomerRequest
                    {
                        Customer = new Models.CreateCustomer
                        {
                            FirstName = shopper.FirstName,
                            LastName = shopper.LastName,
                            Email = shopper.Email,
                            Reference = shopper.Reference
                        }
                    }
                },
                SendOnce,
                token);
            return response.Customer.Id ?? throw UnknownOutcome("create customer");
        });

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<CustomerSubscription>>("list subscriptions", async token =>
        {
            var subscriptions = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token);

            return subscriptions
                .Where(response => response.Subscription is not null)
                .Select(response => Map(response.Subscription!))
                .ToList();
        }, cancellationToken);

    public Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle,
        string subscriptionReference) =>
        WriteAsync("create subscription", async token =>
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new Models.CreateSubscriptionRequest
                    {
                        Subscription = new Models.CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = subscriptionReference,
                            // No card is captured, so the shopper is billed by invoice.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                SendOnce,
                token);

            return response.Subscription is { } subscription
                ? Map(subscription)
                : throw UnknownOutcome("create subscription");
        });

    public Task<CustomerSubscription?> FindSubscriptionAsync(string subscriptionReference,
        CancellationToken cancellationToken) =>
        ReadAsync("look up subscription", async token =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = subscriptionReference },
                    cancellationToken: token);
                return response.Subscription is { } subscription ? Map(subscription) : null;
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, cancellationToken);

    private static CustomerSubscription Map(Models.Subscription subscription) => new(
        subscription.Id,
        subscription.Reference,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        subscription.Currency,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit?.Value,
        subscription.State?.Value,
        subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        subscription.CreatedAt,
        subscription.CancelAtEndOfPeriod ?? false);

    private async Task<T> ReadAsync<T>(string action, Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ReadBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (Exception ex) when (IsProviderFailure(ex, cancellationToken))
        {
            throw Translate(ex, action, isWrite: false);
        }
    }

    private async Task<T> WriteAsync<T>(string action, Func<CancellationToken, Task<T>> call)
    {
        using var budget = new CancellationTokenSource(WriteBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (Exception ex) when (IsProviderFailure(ex, CancellationToken.None))
        {
            throw Translate(ex, action, isWrite: true);
        }
    }

    // The caller's own cancellation is not a provider failure and is left to propagate.
    private static bool IsProviderFailure(Exception ex, CancellationToken callerToken) =>
        ex is SdkException || (ex is OperationCanceledException && !callerToken.IsCancellationRequested);

    private BillingException Translate(Exception exception, string action, bool isWrite)
    {
        var translated = exception switch
        {
            // Nothing was sent.
            AuthSchemeException => ProviderFailure(exception),
            // A success whose body cannot be read: the call may well have happened.
            ResponseDeserializationException { StatusCode: >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices } =>
                isWrite ? UnknownOutcome(action, exception) : ProviderFailure(exception),
            ApiException api => FromStatus(api, action, isWrite),
            // No usable answer: connection failure, timeout, or our own budget running out.
            _ => isWrite
                ? UnknownOutcome(action, exception)
                : new BillingException(BillingErrorKind.Unavailable,
                    "The billing provider could not be reached. Please try again.", exception)
        };

        // The exception message and URL can carry the customer reference, so only the facts are logged.
        _logger.LogWarning("Maxio {Action} failed: {ExceptionType}, status {Status}, treated as {Kind}. {ProviderErrors}",
            action, exception.GetType().Name, (int?)(exception as ApiException)?.StatusCode, translated.Kind,
            string.Join("; ", translated.Errors));

        return translated;
    }

    private static BillingException FromStatus(ApiException exception, string action, bool isWrite)
    {
        var status = (int)exception.StatusCode;
        return status switch
        {
            422 => new BillingException(BillingErrorKind.Rejected,
                "The billing provider rejected the request.", exception, ProviderErrors(exception)),
            429 => new BillingException(BillingErrorKind.Unavailable,
                "The billing provider is busy. Please try again shortly.", exception),
            408 or >= 500 => isWrite
                ? UnknownOutcome(action, exception)
                : new BillingException(BillingErrorKind.Unavailable,
                    "The billing provider is unavailable. Please try again.", exception),
            // Includes 401, 403 and 404: our configuration is wrong, not the caller's request.
            _ => ProviderFailure(exception)
        };
    }

    private static IReadOnlyList<string> ProviderErrors(ApiException exception)
    {
        if (exception is ApiException<CreateSubscriptionError> subscription
            && subscription.Error.TryGetErrorListResponseModel(out var list))
        {
            return list.Errors;
        }

        if (exception is ApiException<CreateCustomerError> customer
            && customer.Error.TryGetCustomerErrorResponseModel(out var model)
            && model.Errors is { } errors)
        {
            if (errors.TryGetListOfString(out var messages))
            {
                return messages;
            }
            if (errors.TryGetCustomerError(out var error) && error.Customer is { } message)
            {
                return new[] { message };
            }
        }

        return Array.Empty<string>();
    }

    private static BillingException ProviderFailure(Exception inner) => new(BillingErrorKind.ProviderFailure,
        "The billing provider could not process the request.", inner);

    private static BillingException UnknownOutcome(string action, Exception? inner = null) =>
        new(BillingErrorKind.OutcomeUnknown, $"The billing provider did not confirm the request to {action}.", inner);

    private static BillingException MissingData(string action) => new(BillingErrorKind.ProviderFailure,
        $"The billing provider returned an incomplete answer to {action}.");
}
