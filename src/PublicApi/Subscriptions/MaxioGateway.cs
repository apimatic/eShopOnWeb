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
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The only class that calls the Maxio SDK. Every SDK failure leaves it as a <see cref="BillingException"/>.
/// </summary>
public class MaxioGateway
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 5;

    // A create must never be re-sent automatically: Maxio takes no idempotency key.
    private static readonly RequestOptions NoRetries = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>The products of the configured family, and whether the page cap cut the list short.</summary>
    public Task<(IReadOnlyList<Product> Products, bool IsTruncated)> ListProductsAsync(CancellationToken cancellationToken) =>
        ReadAsync<(IReadOnlyList<Product>, bool)>("list plans", async () =>
        {
            var products = new List<Product>();
            for (var page = 1; page <= MaxPlanPages; page++)
            {
                var items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                        Page = page,
                        PerPage = PlansPerPage
                    },
                    cancellationToken: cancellationToken);

                products.AddRange(items.Select(i => i.Product));
                if (items.Count < PlansPerPage)
                {
                    return (products, false);
                }
            }

            _logger.LogWarning("The plan list was cut short after {Pages} pages", MaxPlanPages);
            return (products, true);
        });

    /// <summary>The Maxio customer id for our reference, or null when Maxio has no such customer.</summary>
    public Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync("look up customer", async () =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: cancellationToken);

                return response.Customer.Id
                    ?? throw new BillingException(StatusCodes.Status502BadGateway, "The billing provider returned an incomplete customer.");
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return (int?)null;
            }
        });

    public Task<int> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken cancellationToken) =>
        WriteAsync("create customer", async () =>
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = email,
                            Reference = reference
                        }
                    }
                },
                NoRetries,
                cancellationToken);

            return response.Customer.Id ?? throw Unknown("create customer");
        });

    public Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<Subscription>>("list subscriptions", async () =>
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);

            return response.Select(r => r.Subscription).OfType<Subscription>().ToList();
        });

    /// <summary>The subscription carrying our reference, or null when Maxio has none.</summary>
    public Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync("look up subscription", async () =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: cancellationToken);

                return response.Subscription;
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public Task<Subscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference, CancellationToken cancellationToken) =>
        WriteAsync("create subscription", async () =>
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = productHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            // No card is captured, so Maxio must not try to charge one.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                NoRetries,
                cancellationToken);

            return response.Subscription ?? throw Unknown("create subscription");
        });

    private async Task<T> ReadAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: false);
        }
    }

    private async Task<T> WriteAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        // A write is only cancelled by its own time budget, after it may already have reached Maxio.
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw Translate(operation, ex, isWrite: true);
        }
    }

    private BillingException Translate(string operation, Exception exception, bool isWrite)
    {
        switch (exception)
        {
            // Must precede ApiException: it derives from it. On a 2xx the body is lost, so a write is unconfirmed.
            case ResponseDeserializationException unreadable when (int)unreadable.StatusCode is >= 200 and < 300:
                return isWrite ? Unknown(operation, unreadable) : BadGateway(operation, unreadable);

            case ApiException api:
                return ForStatus(operation, api, isWrite);

            case SdkConnectionException or OperationCanceledException:
                if (isWrite)
                {
                    return Unknown(operation, exception);
                }

                _logger.LogError(exception, "Maxio was unreachable during '{Operation}'", operation);
                return new BillingException(StatusCodes.Status503ServiceUnavailable,
                    "The billing provider is not reachable right now. Try again shortly.", exception);

            default:
                return BadGateway(operation, exception);
        }
    }

    private BillingException ForStatus(string operation, ApiException exception, bool isWrite)
    {
        var status = (int)exception.StatusCode;
        var errors = ProviderErrors(exception);

        if (isWrite && (status == StatusCodes.Status408RequestTimeout || status >= 500))
        {
            return Unknown(operation, exception);
        }

        _logger.LogWarning("Maxio refused '{Operation}' with status {Status}: {Errors}", operation, status, errors);

        return status switch
        {
            StatusCodes.Status422UnprocessableEntity => new BillingException(status,
                errors.Length > 0 ? $"The billing provider rejected the request: {errors}" : "The billing provider rejected the request.",
                exception),
            StatusCodes.Status429TooManyRequests => new BillingException(StatusCodes.Status503ServiceUnavailable,
                "The billing provider is busy. Try again shortly.", exception),
            _ => BadGateway(operation, exception)
        };
    }

    private static string ProviderErrors(ApiException exception)
    {
        switch (exception)
        {
            case ApiException<CreateSubscriptionError> subscription
                when subscription.Error.TryGetErrorListResponseModel(out var list):
                return string.Join("; ", list.Errors);

            case ApiException<CreateCustomerError> customer
                when customer.Error.TryGetCustomerErrorResponseModel(out var model) && model.Errors is { } union:
                if (union.TryGetListOfString(out var messages))
                {
                    return string.Join("; ", messages);
                }

                return union.TryGetCustomerError(out var error) ? error.Customer ?? string.Empty : string.Empty;

            default:
                return string.Empty;
        }
    }

    private BillingException BadGateway(string operation, Exception exception)
    {
        // Covers rejected credentials, a wrong family handle and unreadable responses: none is the caller's fault.
        _logger.LogError(exception, "Maxio call '{Operation}' failed", operation);
        return new BillingException(StatusCodes.Status502BadGateway, "The billing provider could not process the request.", exception);
    }

    private BillingException Unknown(string operation, Exception? exception = null)
    {
        _logger.LogError(exception, "Maxio did not confirm '{Operation}'; its outcome is unknown", operation);
        return new BillingException(StatusCodes.Status503ServiceUnavailable,
            "The billing provider did not confirm the request. Check your subscriptions before trying again.",
            exception, outcomeUnknown: true);
    }
}
