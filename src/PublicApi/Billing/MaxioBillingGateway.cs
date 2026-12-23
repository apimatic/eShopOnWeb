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
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The only class that calls the Maxio Advanced Billing SDK. It returns application types and turns every
/// SDK failure into a <see cref="BillingException"/>.
/// </summary>
public class MaxioBillingGateway
{
    internal const int PlansPageSize = 200;
    internal const int PlansMaxPages = 10;

    // Neither customer nor subscription creation takes an idempotency key, so a write is sent exactly once.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>The non-archived products of the configured product family.</summary>
    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
        => CallAsync("list plans", async () =>
        {
            var plans = new List<SubscriptionPlanDto>();

            for (var page = 1; page <= PlansMaxPages; page++)
            {
                var products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlansPageSize
                    },
                    cancellationToken: cancellationToken);

                plans.AddRange(products
                    .Select(response => response.Product)
                    .Where(product => product.ArchivedAt is null && !string.IsNullOrEmpty(product.Handle))
                    .Select(ToPlan));

                if (products.Count < PlansPageSize)
                {
                    return new PlanCatalog(plans, IsTruncated: false);
                }
            }

            return new PlanCatalog(plans, IsTruncated: true);
        });

    /// <summary>Returns null when no customer has this reference.</summary>
    public Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken)
        => CallAsync<int?>("read customer", async () =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: cancellationToken);

                return response.Customer.Id ?? throw Unreadable("read customer");
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public Task<int> CreateCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken)
        => CallAsync("create customer", async () =>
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
                SendOnce,
                cancellationToken);

            return response.Customer.Id ?? throw Unreadable("create customer");
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
        => CallAsync<IReadOnlyList<SubscriptionDto>>("list subscriptions", async () =>
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);

            return responses
                .Select(response => response.Subscription)
                .OfType<Subscription>()
                .Select(ToSubscription)
                .ToList();
        });

    public Task<SubscriptionDto> CreateSubscriptionAsync(int customerId, string productHandle, string reference,
        CancellationToken cancellationToken)
        => CallAsync("create subscription", async () =>
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = productHandle,
                            Reference = reference,
                            // eShopOnWeb captures no card, so the shopper is invoiced. With the default
                            // (automatic) collection Maxio refuses a priced plan without a payment method.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                SendOnce,
                cancellationToken);

            return ToSubscription(response.Subscription ?? throw Unreadable("create subscription"));
        });

    /// <summary>Returns null when no subscription has this reference.</summary>
    public Task<SubscriptionDto?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
        => CallAsync<SubscriptionDto?>("find subscription", async () =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: cancellationToken);

                return response.Subscription is null ? null : ToSubscription(response.Subscription);
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    private static SubscriptionPlanDto ToPlan(Product product) => new()
    {
        ProductId = product.Id,
        ProductHandle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.Value
    };

    private static SubscriptionDto ToSubscription(Subscription subscription)
    {
        var state = subscription.State?.Value;
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents;

        return new SubscriptionDto
        {
            Id = subscription.Id ?? throw Unreadable("read subscription"),
            ProductHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            State = state,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit?.Value,
            // An ended subscription is not billed again, whatever dates are left on it.
            NextBillingDate = SubscriptionStates.IsEnded(state)
                ? null
                : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt
        };
    }

    private async Task<T> CallAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        // Must precede the ApiException arms: it derives from ApiException but is not an ApiException<T>.
        catch (ResponseDeserializationException ex)
        {
            throw Rejected(operation, ex.StatusCode, Array.Empty<string>(), ex);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var errors = ex.Error.Match(
                onCustomerErrorResponseModel: Describe,
                otherwise: _ => Array.Empty<string>());
            throw Rejected(operation, ex.StatusCode, errors, ex);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var errors = ex.Error.Match(
                onErrorListResponseModel: model => model.Errors,
                otherwise: _ => Array.Empty<string>());
            throw Rejected(operation, ex.StatusCode, errors, ex);
        }
        catch (ApiException ex)
        {
            throw Rejected(operation, ex.StatusCode, Array.Empty<string>(), ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out during {Operation}.", operation);
            throw new BillingException(StatusCodes.Status504GatewayTimeout,
                "The billing provider did not answer in time.", ex, outcomeUnknown: true);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio could not be reached during {Operation}.", operation);
            throw new BillingException(StatusCodes.Status502BadGateway,
                "The billing provider could not be reached.", ex, outcomeUnknown: true);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials could not be applied during {Operation}.", operation);
            throw new BillingException(StatusCodes.Status502BadGateway, "Billing is currently unavailable.", ex);
        }
    }

    private BillingException Rejected(string operation, HttpStatusCode providerStatus, IReadOnlyList<string> errors,
        Exception exception)
    {
        var status = (int)providerStatus;
        // A 2xx that cannot be read, a timeout at the provider or a server error may all follow an applied write.
        var outcomeUnknown = status is < 300 or StatusCodes.Status408RequestTimeout or >= 500;
        var level = status is >= 400 and < 500 and not (401 or 403) ? LogLevel.Warning : LogLevel.Error;

        _logger.Log(level, exception, "Maxio answered {Status} to {Operation}. Errors: {Errors}",
            status, operation, string.Join("; ", errors));

        return status switch
        {
            StatusCodes.Status422UnprocessableEntity => new BillingException(StatusCodes.Status422UnprocessableEntity,
                errors.Count == 0
                    ? "The billing provider rejected the request."
                    : "The billing provider rejected the request: " + string.Join("; ", errors),
                exception),
            StatusCodes.Status429TooManyRequests => new BillingException(StatusCodes.Status503ServiceUnavailable,
                "The billing provider is busy. Try again shortly.", exception),
            _ => new BillingException(StatusCodes.Status502BadGateway,
                "Billing is currently unavailable.", exception, outcomeUnknown)
        };
    }

    private static BillingException Unreadable(string operation)
        => new(StatusCodes.Status502BadGateway, "Billing is currently unavailable.",
            new InvalidOperationException($"Maxio's answer to '{operation}' was missing required data."),
            outcomeUnknown: true);

    private static IReadOnlyList<string> Describe(CustomerErrorResponseModel model)
    {
        if (model.Errors is null)
        {
            return Array.Empty<string>();
        }

        return model.Errors.Match(
            onCustomerError: error => error.Customer is null ? Array.Empty<string>() : new[] { error.Customer },
            onListOfString: errors => errors,
            otherwise: _ => Array.Empty<string>());
    }
}
