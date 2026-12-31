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
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// The only code that talks to the Maxio SDK. It maps SDK models to the application's and every
/// SDK failure to a <see cref="BillingException"/>.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 5;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    // Writes are sent once: after a failure the caller checks what the provider holds instead.
    private static RequestOptions NoRetries => new() { MaxRetries = 0 };

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        ReadAsync("list plans", async () =>
        {
            var plans = new List<SubscriptionPlan>();
            var truncated = false;
            for (var page = 1; page <= MaxPlanPages; page++)
            {
                var products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlansPerPage
                    },
                    cancellationToken: cancellationToken);

                plans.AddRange(products
                    .Select(p => p.Product)
                    .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle) && p.PriceInCents is not null)
                    .Select(p => new SubscriptionPlan(
                        p.Handle!,
                        p.Name ?? p.Handle!,
                        p.Description,
                        p.PriceInCents!.Value,
                        p.Interval,
                        p.IntervalUnit?.Value)));

                if (products.Count < PlansPerPage)
                {
                    break;
                }

                truncated = page == MaxPlanPages;
            }

            return new PlanCatalog(plans.OrderBy(p => p.PriceInCents).ToList(), truncated);
        });

    public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync<BillingCustomer?>("read customer", async () =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: cancellationToken);
                return ToCustomer(response) ?? throw UnreadableResponse("read customer");
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken) =>
        WriteAsync("create customer", async () =>
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = customer.FirstName,
                            LastName = customer.LastName,
                            Email = customer.Email,
                            Reference = customer.Reference
                        }
                    }
                },
                NoRetries,
                cancellationToken);

            return ToCustomer(response);
        });

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<CustomerSubscription>>("list subscriptions", async () =>
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);

            // A subscription that cannot be read must not be dropped: the duplicate check relies on this list.
            return responses
                .Select(r => ToSubscription(r.Subscription) ?? throw UnreadableResponse("list subscriptions"))
                .ToList();
        });

    public Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken) =>
        WriteAsync("create subscription", async () =>
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = subscription.PlanHandle,
                            CustomerId = subscription.CustomerId,
                            Reference = subscription.Reference,
                            // The store captures no card, so Maxio invoices the shopper. Under automatic
                            // collection it refuses a paid signup that has no payment method on file.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                NoRetries,
                cancellationToken);

            return ToSubscription(response.Subscription);
        });

    public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync<CustomerSubscription?>("find subscription", async () =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: cancellationToken);
                return ToSubscription(response.Subscription) ?? throw UnreadableResponse("find subscription");
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    private static BillingCustomer? ToCustomer(CustomerResponse response) =>
        response.Customer.Id is int id ? new BillingCustomer(id) : null;

    private static CustomerSubscription? ToSubscription(Subscription? subscription) =>
        subscription?.Id is not int id
            ? null
            : new CustomerSubscription(
                id,
                subscription.Product?.Handle,
                subscription.Product?.Name,
                subscription.ProductPriceInCents,
                subscription.Currency,
                subscription.Product?.Interval,
                subscription.Product?.IntervalUnit?.Value,
                subscription.State?.Value ?? "unknown",
                subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
                subscription.Reference,
                subscription.CreatedAt);

    private async Task<T> ReadAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        // Cancellation is left to the caller, which knows whether it was its own time limit.
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: false);
        }
    }

    private async Task<T> WriteAsync<T>(string operation, Func<Task<T?>> call) where T : class
    {
        try
        {
            // A success without an id may still have created something.
            return await call() ?? throw UnknownOutcome(null);
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: true);
        }
        catch (OperationCanceledException ex)
        {
            // The request may already have reached the provider.
            throw UnknownOutcome(ex);
        }
    }

    private BillingException Translate(string operation, SdkException exception, bool isWrite)
    {
        var status = (exception as ApiException)?.StatusCode;
        _logger.Log(status == HttpStatusCode.UnprocessableEntity ? LogLevel.Warning : LogLevel.Error,
            "Maxio call '{Operation}' failed: {FailureType}, HTTP status {StatusCode}.",
            operation, exception.GetType().Name, (int?)status);

        return exception switch
        {
            // Our credential is missing or unusable: nothing was sent.
            AuthSchemeException => Unavailable(exception),
            ApiException api => FromStatus(api, isWrite),
            // No usable response: a write may still have landed.
            _ when isWrite => UnknownOutcome(exception),
            SdkTimeoutException => new BillingException(BillingFailure.Timeout,
                "The billing provider did not answer in time.", exception),
            _ => Unavailable(exception)
        };
    }

    private BillingException FromStatus(ApiException exception, bool isWrite)
    {
        var status = (int)exception.StatusCode;

        // A success we could not read, a request timeout or a server error says nothing about a write.
        if (isWrite && (status < 400 || status == 408 || status >= 500))
        {
            return UnknownOutcome(exception);
        }

        return exception.StatusCode switch
        {
            HttpStatusCode.UnprocessableEntity => Rejected(exception),
            HttpStatusCode.TooManyRequests => new BillingException(BillingFailure.RateLimited,
                "The billing provider is busy. Try again shortly.", exception),
            HttpStatusCode.RequestTimeout => new BillingException(BillingFailure.Timeout,
                "The billing provider did not answer in time.", exception),
            // Bad credentials, a missing product family and the like are ours, not the caller's.
            _ => Unavailable(exception)
        };
    }

    private BillingException Rejected(ApiException exception)
    {
        var errors = ProviderErrors(exception);
        if (errors.Count > 0)
        {
            _logger.LogWarning("Maxio rejected the request: {Errors}", string.Join("; ", errors));
        }

        return new BillingException(BillingFailure.Rejected,
            errors.Count > 0
                ? $"The billing provider rejected the request: {string.Join("; ", errors)}"
                : "The billing provider rejected the request.",
            exception);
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

    private BillingException UnreadableResponse(string operation)
    {
        _logger.LogError("Maxio call '{Operation}' returned a response without the expected fields.", operation);
        return Unavailable(null);
    }

    private static BillingException Unavailable(Exception? inner) =>
        new(BillingFailure.Unavailable, "The billing provider is currently unavailable.", inner);

    private static BillingException UnknownOutcome(Exception? inner) =>
        new(BillingFailure.OutcomeUnknown, "The billing provider did not confirm the request.", inner);
}
