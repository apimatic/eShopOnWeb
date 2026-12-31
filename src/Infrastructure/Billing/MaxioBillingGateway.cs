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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// The only class that talks to Maxio. Translates its models into ours and every SDK failure into a
/// <see cref="BillingException"/> whose message is safe to show.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 25;

    private const string UnavailableMessage = "The billing provider is not available right now. Please try again later.";
    private const string FaultMessage = "The billing provider could not process the request.";

    // Neither create accepts an idempotency key, so neither may ever be sent twice.
    private static readonly RequestOptions _sendOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(15) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var products = await ReadPlanPageAsync(page, cancellationToken);
            plans.AddRange(products
                .Select(p => p.Product)
                // Without a handle a product cannot be subscribed to.
                .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(ToPlan));

            if (products.Count < PlanPageSize)
            {
                return new SubscriptionPlanList(plans, IsTruncated: false);
            }
        }

        _logger.LogWarning("The product family has more than {MaxProducts} products; the plan list is truncated.", MaxPlanPages * PlanPageSize);
        return new SubscriptionPlanList(plans, IsTruncated: true);
    }

    private async Task<IReadOnlyList<ProductResponse>> ReadPlanPageAsync(int page, CancellationToken cancellationToken)
    {
        const string operation = "list plans";
        try
        {
            return await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = PlanPageSize
                },
                cancellationToken: cancellationToken);
        }
        // Not only ApiException<ListProductsForProductFamilyError>: a 404 whose body is not the declared JSON
        // string arrives as ResponseDeserializationException.
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogError("Maxio has no product family with the handle configured in {Setting}.",
                $"{MaxioSettings.SectionName}:{nameof(MaxioSettings.ProductFamilyHandle)}");
            throw new BillingException(BillingFailure.ProviderFault, FaultMessage, ex);
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex);
        }
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "find customer";
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);
            return new BillingCustomer(response.Customer.Id ?? throw Unusable(operation));
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex);
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(BillingCustomerDetails customer)
    {
        const string operation = "create customer";
        try
        {
            // No cancellation token: once sent, the write must run its course even if the shopper leaves.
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
                _sendOnce,
                CancellationToken.None);
            return new BillingCustomer(response.Customer.Id ?? throw new BillingOutcomeUnknownException(operation));
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.Error.TryGetCustomerErrorResponseModel(out var body))
        {
            throw Rejected(operation, ex, body.Errors?.Match(
                onCustomerError: e => e.Customer is null ? [] : [e.Customer],
                onListOfString: messages => messages,
                otherwise: _ => (IReadOnlyList<string>)[]));
        }
        catch (SdkException ex)
        {
            throw TranslateWrite(operation, ex);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        const string operation = "list subscriptions";
        try
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken);
            return response
                .Select(r => ToSubscription(r.Subscription) ?? throw Unusable(operation))
                .ToList();
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex);
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference)
    {
        const string operation = "create subscription";
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = planHandle,
                            Reference = reference,
                            // The shop captures no card, so there is nothing to charge automatically.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                _sendOnce,
                CancellationToken.None);
            return ToSubscription(response.Subscription) ?? throw new BillingOutcomeUnknownException(operation);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var body))
        {
            throw Rejected(operation, ex, body.Errors);
        }
        catch (SdkException ex)
        {
            throw TranslateWrite(operation, ex);
        }
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "find subscription";
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken);
            return ToSubscription(response.Subscription) ?? throw Unusable(operation);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex);
        }
    }

    public async Task<CustomerSubscription?> GetSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        const string operation = "read subscription";
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: cancellationToken);
            return ToSubscription(response.Subscription) ?? throw Unusable(operation);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex);
        }
    }

    private static SubscriptionPlan ToPlan(Product product) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        product.Description,
        ToAmount(product.PriceInCents),
        product.Interval,
        product.IntervalUnit?.Value,
        product.RequireCreditCard ?? false);

    private static CustomerSubscription? ToSubscription(Subscription? subscription)
    {
        if (subscription?.Id is not int id)
        {
            return null;
        }

        var state = subscription.State?.Value;
        return new CustomerSubscription(
            id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            // What this subscriber pays, which may differ from what the plan costs today.
            ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents),
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            state,
            CustomerSubscription.IsEndedState(state) ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CancelAtEndOfPeriod ?? false,
            subscription.CreatedAt);
    }

    private static decimal? ToAmount(long? cents) => cents / 100m;

    /// <summary>For a create: a failure after which the write may still have happened is reported as unknown.</summary>
    private Exception TranslateWrite(string operation, SdkException exception)
    {
        var mayHaveLanded = exception switch
        {
            // Nothing usable came back.
            SdkConnectionException => true,
            // Unreadable success, server error, or a gateway giving up on a request it had passed on.
            ApiException ex => (int)ex.StatusCode is < 300 or 408 or >= 500,
            _ => false
        };
        if (!mayHaveLanded)
        {
            return Translate(operation, exception);
        }

        _logger.LogError("Maxio '{Operation}' ended without a usable answer ({Reason}); checking what happened.", operation, Describe(exception));
        return new BillingOutcomeUnknownException(operation, exception);
    }

    private BillingException Translate(string operation, SdkException exception)
    {
        // Describe() rather than the exception itself: its URL carries the customer reference, a user name.
        var reason = Describe(exception);
        switch (exception)
        {
            case AuthSchemeException:
            case ApiException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }:
                // Our credentials, not the shopper's: must not reach them as a 401.
                _logger.LogError("Maxio refused our credentials for '{Operation}' ({Reason}).", operation, reason);
                return new BillingException(BillingFailure.ProviderFault, FaultMessage, exception);

            case SdkConnectionException:
            case ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout }:
            case ApiException { StatusCode: >= HttpStatusCode.InternalServerError }:
                _logger.LogWarning("Maxio is unavailable for '{Operation}' ({Reason}).", operation, reason);
                return new BillingException(BillingFailure.Unavailable, UnavailableMessage, exception);

            case ApiException { StatusCode: HttpStatusCode.UnprocessableEntity }:
                return Rejected(operation, exception, null);

            default:
                _logger.LogError("Maxio '{Operation}' failed unexpectedly ({Reason}).", operation, reason);
                return new BillingException(BillingFailure.ProviderFault, FaultMessage, exception);
        }
    }

    private BillingException Rejected(string operation, SdkException exception, IReadOnlyList<string>? messages)
    {
        var details = string.Join(" ", messages ?? []);
        _logger.LogWarning("Maxio rejected '{Operation}' ({Reason}): {Details}", operation, Describe(exception), details);
        return new BillingException(
            BillingFailure.Rejected,
            details.Length == 0 ? "The billing provider rejected the request." : $"The billing provider rejected the request: {details}",
            exception);
    }

    private BillingException Unusable(string operation)
    {
        _logger.LogError("Maxio answered '{Operation}' without the expected data.", operation);
        return new BillingException(BillingFailure.ProviderFault, FaultMessage);
    }

    private static string Describe(SdkException exception) => exception is ApiException api
        ? $"{exception.GetType().Name.Split('`')[0]}, HTTP {(int)api.StatusCode}"
        : $"{exception.GetType().Name}, {exception.InnerException?.GetType().Name ?? "no cause"}";
}
