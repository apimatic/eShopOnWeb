using System;
using System.Collections.Generic;
using System.Diagnostics;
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

/// <summary>
/// The only class that talks to Maxio Advanced Billing. SDK types and SDK exceptions stop here.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 10;

    // Neither write accepts an idempotency key, so each is sent exactly once.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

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

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<BillingPlan>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var request = new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{_options.ProductFamilyHandle}",
                Page = page,
                PerPage = PageSize
            };
            var products = await ReadAsync("ListProductsForProductFamily",
                () => _client.ProductFamilies.ListProductsForProductFamily(request, cancellationToken: cancellationToken));

            plans.AddRange(products
                .Select(r => r.Product)
                .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
                .Select(ToPlan));

            if (products.Count < PageSize)
            {
                return new PlanCatalog(plans, IsTruncated: false);
            }
        }

        _logger.LogWarning("The plan list was cut off after {Pages} pages.", MaxPages);
        return new PlanCatalog(plans, IsTruncated: true);
    }

    public async Task<int?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken)
    {
        var request = new ReadCustomerByReferenceRequest { Reference = customerReference };
        var response = await ReadAsync("ReadCustomerByReference", async () =>
        {
            try
            {
                return await _client.Customers.ReadCustomerByReference(request, cancellationToken: cancellationToken);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

        if (response is null)
        {
            return null;
        }

        // A customer without an id is an unusable answer, not an absent customer.
        return response.Customer.Id ?? throw new BillingUnavailableException();
    }

    public async Task<int> CreateCustomerAsync(NewBillingCustomer customer)
    {
        const string operation = "CreateCustomer";
        var request = new CreateCustomerOperationRequest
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
        };

        try
        {
            var response = await _client.Customers.CreateCustomer(request, SendOnce);
            return response.Customer.Id ?? throw new BillingOutcomeUnknownException();
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw WriteFailure(operation, ex, ErrorMessages(ex.Error));
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw WriteFailure(operation, ex);
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken)
    {
        var request = new ListCustomerSubscriptionsRequest { CustomerId = customerId };
        var responses = await ReadAsync("ListCustomerSubscriptions",
            () => _client.Customers.ListCustomerSubscriptions(request, cancellationToken: cancellationToken));

        return responses
            .Select(r => ToSubscription(r.Subscription))
            .OfType<BillingSubscription>()
            .ToList();
    }

    public async Task<BillingSubscription?> FindSubscriptionAsync(string subscriptionReference,
        CancellationToken cancellationToken)
    {
        var request = new FindSubscriptionRequest { Reference = subscriptionReference };
        return await ReadAsync("FindSubscription", async () =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(request, cancellationToken: cancellationToken);
                return ToSubscription(response.Subscription);
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(int customerId, BillingPlan plan,
        string subscriptionReference)
    {
        const string operation = "CreateSubscription";
        var request = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = plan.Handle,
                    Reference = subscriptionReference,
                    // This application captures no payment method. Under automatic collection Maxio refuses a
                    // priced plan without one, so shoppers are invoiced instead. A plan that requires a
                    // payment method keeps the default, and Maxio refuses it.
                    PaymentCollectionMethod = plan.RequiresPaymentMethod ? null : CollectionMethod.Remittance
                }
            }
        };

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(request, SendOnce);
            return ToSubscription(response.Subscription) ?? throw new BillingOutcomeUnknownException();
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var errors = ex.Error.TryGetErrorListResponseModel(out var body) ? body.Errors : Array.Empty<string>();
            throw WriteFailure(operation, ex, errors);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw WriteFailure(operation, ex);
        }
    }

    /// <summary>
    /// Every failed read means the same to the caller: there is no trustworthy answer.
    /// </summary>
    private async Task<T> ReadAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            LogFailure(operation, ex);
            throw new BillingUnavailableException(ex);
        }
    }

    /// <summary>
    /// Sorts a failed write into refused, not sent, or unknown.
    /// </summary>
    private Exception WriteFailure(string operation, Exception exception, IReadOnlyList<string>? errors = null)
    {
        LogFailure(operation, exception, errors);

        if (exception is AuthSchemeException)
        {
            return new BillingUnavailableException(exception);
        }

        if (exception is ApiException api)
        {
            var status = (int)api.StatusCode;
            if (status is 401 or 403 or 429)
            {
                return new BillingUnavailableException(exception);
            }

            if (status is >= 400 and < 500 && status != 408)
            {
                return new BillingRejectedException(errors ?? Array.Empty<string>(), exception);
            }
        }

        // No answer, a server error, or a success we could not read.
        return new BillingOutcomeUnknownException(exception);
    }

    private void LogFailure(string operation, Exception exception, IReadOnlyList<string>? errors = null)
    {
        // Exception messages carry the request URL, so only the type and status are logged.
        var status = exception is ApiException api ? (int?)api.StatusCode : null;
        _logger.LogWarning("Maxio {Operation} failed: {ErrorType}, status {Status}, errors {Errors}, trace {TraceId}",
            operation, exception.GetType().Name, status,
            errors is null ? string.Empty : string.Join("; ", errors), Activity.Current?.TraceId.ToString());
    }

    private static IReadOnlyList<string> ErrorMessages(CreateCustomerError error)
    {
        if (!error.TryGetCustomerErrorResponseModel(out var body) || body.Errors is null)
        {
            return Array.Empty<string>();
        }

        if (body.Errors.TryGetListOfString(out var list))
        {
            return list;
        }

        return body.Errors.TryGetCustomerError(out var customerError) && customerError.Customer is not null
            ? new[] { customerError.Customer }
            : Array.Empty<string>();
    }

    private static BillingPlan ToPlan(Product product) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        product.Description,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit?.Value,
        product.TrialInterval,
        product.InitialChargeInCents,
        product.RequireCreditCard ?? false);

    private static BillingSubscription? ToSubscription(Subscription? subscription)
    {
        if (subscription?.Id is not int id)
        {
            return null;
        }

        var state = subscription.State?.Value;
        return new BillingSubscription(
            id,
            subscription.Reference,
            state,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            BillingSubscription.IsLiveState(state)
                ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt
                : null,
            subscription.CancelAtEndOfPeriod ?? false,
            subscription.CreatedAt);
    }
}
