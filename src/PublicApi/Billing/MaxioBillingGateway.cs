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
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Maxio Advanced Billing as the billing system of record.</summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;
    private const string CustomerLastName = "Shopper";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    // Writes are sent once: a repeat could enroll the shopper twice.
    private static RequestOptions SendOnce => new() { MaxRetries = 0 };

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        const string operation = "list plans";
        var plans = new List<SubscriptionPlan>();

        try
        {
            for (var page = 1; page <= MaxPlanPages; page++)
            {
                var products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                        Page = page,
                        PerPage = PlanPageSize
                    },
                    cancellationToken: cancellationToken);

                plans.AddRange(products
                    .Select(p => p.Product)
                    .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
                    .Select(ToPlan));

                if (products.Count < PlanPageSize)
                {
                    return new PlanCatalog(plans, Truncated: false);
                }
            }

            return new PlanCatalog(plans, Truncated: true);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogError(ex, "Maxio has no product family with the handle in Maxio:ProductFamilyHandle");
            throw new BillingConfigurationException("The subscription plan catalog is not configured correctly.", ex);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw ReadFailure(ex, operation);
        }
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "find customer";
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);

            return ToCustomer(response.Customer)
                ?? throw new BillingUnavailableException("The billing system returned an incomplete customer.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw ReadFailure(ex, operation);
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        const string operation = "create customer";
        var atSign = subscriber.Email.IndexOf('@');

        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            // eShopOnWeb keeps no personal names, so they are derived from the sign-in.
                            FirstName = atSign > 0 ? subscriber.Email[..atSign] : subscriber.UserName,
                            LastName = CustomerLastName,
                            Email = subscriber.Email,
                            Reference = subscriber.CustomerReference
                        }
                    }
                },
                SendOnce,
                cancellationToken);

            return ToCustomer(response.Customer)
                ?? throw new BillingOutcomeUnknownException("The billing system returned an incomplete customer.");
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var errors = ex.Error.TryGetCustomerErrorResponseModel(out var body)
                ? Describe(body)
                : Array.Empty<string>();
            throw WriteFailure(ex, operation, errors);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw WriteFailure(ex, operation);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken)
    {
        const string operation = "list subscriptions";
        try
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);

            return response
                .Select(r => r.Subscription)
                .OfType<Subscription>()
                .Select(ToSubscription)
                .ToList();
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw ReadFailure(ex, operation);
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, SubscriptionPlan plan,
        string reference, CancellationToken cancellationToken)
    {
        const string operation = "create subscription";
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        // No card is captured here. A plan that needs no payment method is billed by invoice
                        // (remittance); with automatic collection Maxio refuses the first charge. A plan
                        // that does need one is left on the default, so Maxio refuses it.
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = plan.RequiresPaymentMethod == true
                                ? null
                                : CollectionMethod.Remittance
                        }
                    }
                },
                SendOnce,
                cancellationToken);

            return response.Subscription is { } subscription
                ? ToSubscription(subscription)
                : throw new BillingOutcomeUnknownException("The billing system returned no subscription.");
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var errors = ex.Error.TryGetErrorListResponseModel(out var body)
                ? body.Errors
                : Array.Empty<string>();
            throw WriteFailure(ex, operation, errors);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw WriteFailure(ex, operation);
        }
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference,
        CancellationToken cancellationToken)
    {
        const string operation = "find subscription";
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);

            return response.Subscription is { } subscription ? ToSubscription(subscription) : null;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw ReadFailure(ex, operation);
        }
    }

    private static SubscriptionPlan ToPlan(Product product) => new(
        product.Handle!,
        product.Name,
        product.Description,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit?.Value,
        product.RequireCreditCard);

    private static BillingCustomer? ToCustomer(Customer customer) =>
        customer.Id is { } id ? new BillingCustomer(id, customer.Reference) : null;

    private static CustomerSubscription ToSubscription(Subscription subscription)
    {
        var state = subscription.State;
        var hasEnded = state is not null
            && (state == SubscriptionState.Canceled
                || state == SubscriptionState.Expired
                || state == SubscriptionState.FailedToCreate
                || state == SubscriptionState.TrialEnded);

        return new CustomerSubscription(
            subscription.Id,
            subscription.Customer?.Id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            state?.Value,
            hasEnded,
            hasEnded ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodEndsAt,
            subscription.CancelAtEndOfPeriod);
    }

    private static IReadOnlyList<string> Describe(CustomerErrorResponseModel body)
    {
        if (body.Errors is null)
        {
            return Array.Empty<string>();
        }

        if (body.Errors.TryGetListOfString(out var messages))
        {
            return messages;
        }

        return body.Errors.TryGetCustomerError(out var error) && error.Customer is not null
            ? new[] { error.Customer }
            : Array.Empty<string>();
    }

    /// <summary>A failed read changed nothing, so it is either a set-up problem or temporary.</summary>
    private BillingException ReadFailure(Exception exception, string operation)
    {
        Log(exception, operation, Array.Empty<string>());

        return exception switch
        {
            AuthSchemeException => Misconfigured(exception),
            ApiException api when IsAuthFailure(api.StatusCode) => Misconfigured(exception),
            _ => new BillingUnavailableException("The billing system is not available right now.", exception)
        };
    }

    /// <summary>
    /// Separates writes that certainly did not happen from those that may have: anything without a
    /// definite refusal from Maxio is treated as unknown.
    /// </summary>
    private BillingException WriteFailure(Exception exception, string operation,
        IReadOnlyList<string>? providerErrors = null)
    {
        providerErrors ??= Array.Empty<string>();
        Log(exception, operation, providerErrors);

        switch (exception)
        {
            case AuthSchemeException:
                return Misconfigured(exception);
            case ApiException api when IsAuthFailure(api.StatusCode):
                return Misconfigured(exception);
            case ApiException { StatusCode: HttpStatusCode.TooManyRequests }:
                return new BillingUnavailableException("The billing system is busy. Try again shortly.", exception);
            case ApiException api when (int)api.StatusCode is >= 400 and < 500
                                       && api.StatusCode != HttpStatusCode.RequestTimeout:
                var detail = providerErrors.Count > 0 ? $" {string.Join(" ", providerErrors)}" : string.Empty;
                return new BillingRejectedException($"The billing system rejected the request.{detail}", exception);
            default:
                return new BillingOutcomeUnknownException("The billing system did not confirm the request.", exception);
        }
    }

    private static bool IsAuthFailure(HttpStatusCode status) =>
        status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private static BillingConfigurationException Misconfigured(Exception exception) =>
        new("Subscription billing is not configured correctly.", exception);

    private void Log(Exception exception, string operation, IReadOnlyList<string> providerErrors)
    {
        var api = exception as ApiException;
        string? requestId = null;
        if (api is not null && api.Headers.TryGetValues("X-Request-Id", out var values))
        {
            requestId = values.FirstOrDefault();
        }

        var isDefiniteRefusal = api is not null
            && (int)api.StatusCode is >= 400 and < 500
            && !IsAuthFailure(api.StatusCode);

        _logger.Log(isDefiniteRefusal ? LogLevel.Warning : LogLevel.Error,
            exception,
            "Maxio {Operation} failed with status {Status}, request id {RequestId}: {Errors}",
            operation,
            (int?)api?.StatusCode,
            requestId ?? "(none)",
            string.Join("; ", providerErrors));
    }
}
