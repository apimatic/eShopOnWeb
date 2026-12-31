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

/// <summary>
/// The only place that talks to Maxio Advanced Billing. Every SDK failure leaves here as a
/// <see cref="BillingException"/> with a caller-safe message.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;

    // The SDK would resend a POST on 408, 429 and 503; a create must be sent once.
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

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var products = await CallAsync("list plans", isWrite: false, () =>
                _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_options.ProductFamilyHandle}",
                        Page = page,
                        PerPage = PlanPageSize
                    },
                    cancellationToken: cancellationToken));

            plans.AddRange(products
                .Select(r => r.Product)
                .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description,
                    p.PriceInCents, p.Interval, p.IntervalUnit?.Value)));

            if (products.Count < PlanPageSize)
            {
                return new SubscriptionPlanList(plans, IsTruncated: false);
            }
        }

        return new SubscriptionPlanList(plans, IsTruncated: true);
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await CallAsync("read customer", isWrite: false, async () =>
        {
            try
            {
                return await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: cancellationToken);
            }
            // Only a 404 means "no such customer"; any other failure must not lead to a create.
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

        return response is null ? null : ToCustomer(response, isWrite: false);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var response = await CallAsync("create customer", isWrite: true, () =>
            _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = subscriber.FirstName,
                            LastName = subscriber.LastName,
                            Email = subscriber.Email,
                            Reference = subscriber.Reference
                        }
                    }
                },
                SendOnce,
                cancellationToken));

        return ToCustomer(response, isWrite: true);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken)
    {
        var responses = await CallAsync("list subscriptions", isWrite: false, () =>
            _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken));

        return responses
            .Select(r => r.Subscription)
            .Where(s => s?.Id is not null)
            .Select(s => ToSubscription(s!))
            .ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string productHandle,
        CancellationToken cancellationToken)
    {
        var response = await CallAsync("create subscription", isWrite: true, () =>
            _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = productHandle,
                            // No card is captured here, so bill by invoice.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                SendOnce,
                cancellationToken));

        if (response.Subscription?.Id is null)
        {
            throw Failure("create subscription", BillingFailure.OutcomeUnknown, null, null);
        }

        return ToSubscription(response.Subscription);
    }

    private BillingCustomer ToCustomer(CustomerResponse response, bool isWrite) =>
        response.Customer.Id is int id
            ? new BillingCustomer(id)
            : throw Failure("read customer id",
                isWrite ? BillingFailure.OutcomeUnknown : BillingFailure.Unavailable, null, null);

    private static CustomerSubscription ToSubscription(Subscription subscription) =>
        new(subscription.Id!.Value,
            subscription.State?.Value,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt,
            subscription.CancelAtEndOfPeriod ?? false);

    private async Task<T> CallAsync<T>(string operation, bool isWrite, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            IReadOnlyList<string>? errors = null;
            if (ex.Error.TryGetErrorListResponseModel(out var body))
            {
                errors = body.Errors;
            }

            throw FromStatus(operation, isWrite, ex, errors);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            IReadOnlyList<string>? errors = null;
            if (ex.Error.TryGetCustomerErrorResponseModel(out var body) && body.Errors is not null)
            {
                if (body.Errors.TryGetListOfString(out var list))
                {
                    errors = list;
                }
                else if (body.Errors.TryGetCustomerError(out var customerError) && customerError.Customer is not null)
                {
                    errors = new[] { customerError.Customer };
                }
            }

            throw FromStatus(operation, isWrite, ex, errors);
        }
        catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // The configured family does not exist on this site.
            throw Failure(operation, BillingFailure.Configuration, ex.StatusCode, ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode < 300)
        {
            throw Failure(operation, isWrite ? BillingFailure.OutcomeUnknown : BillingFailure.Unavailable,
                ex.StatusCode, ex);
        }
        // Every other error status, including error bodies that could not be read.
        catch (ApiException ex)
        {
            throw FromStatus(operation, isWrite, ex, null);
        }
        catch (AuthSchemeException ex)
        {
            throw Failure(operation, BillingFailure.Configuration, null, ex);
        }
        // Connection failures and timeouts: a write may or may not have landed.
        catch (SdkException ex)
        {
            throw Failure(operation, isWrite ? BillingFailure.OutcomeUnknown : BillingFailure.Unavailable, null, ex);
        }
        catch (OperationCanceledException ex) when (isWrite)
        {
            throw Failure(operation, BillingFailure.OutcomeUnknown, null, ex);
        }
    }

    private BillingException FromStatus(string operation, bool isWrite, ApiException ex, IReadOnlyList<string>? errors)
    {
        var status = (int)ex.StatusCode;
        var failure = status switch
        {
            401 or 403 => BillingFailure.Configuration,
            429 => BillingFailure.RateLimited,
            >= 400 and < 500 and not 408 => BillingFailure.Rejected,
            _ => isWrite ? BillingFailure.OutcomeUnknown : BillingFailure.Unavailable
        };

        return Failure(operation, failure, ex.StatusCode, ex, errors);
    }

    private BillingException Failure(string operation, BillingFailure failure, HttpStatusCode? status,
        Exception? cause, IReadOnlyList<string>? errors = null)
    {
        var requestId = cause is ApiException api && api.Headers.TryGetValues("X-Request-Id", out var values)
            ? string.Join(",", values)
            : null;
        var level = failure is BillingFailure.Configuration or BillingFailure.OutcomeUnknown
            ? LogLevel.Error
            : LogLevel.Warning;

        // Exception messages from the SDK can carry the request URL, so only the type is logged.
        _logger.Log(level,
            "Maxio {Operation} failed: {Failure}, HTTP {Status}, request id {RequestId}, {ExceptionType}, errors: {Errors}",
            operation, failure, (int?)status, requestId, cause?.GetType().Name, errors is null ? null : string.Join("; ", errors));

        var message = failure switch
        {
            BillingFailure.Rejected => "The billing system rejected the request.",
            BillingFailure.Configuration => "Subscription billing is not correctly configured.",
            BillingFailure.RateLimited => "The billing system is busy. Please try again shortly.",
            BillingFailure.OutcomeUnknown =>
                "The billing system did not confirm the change. Check your subscriptions before trying again.",
            _ => "The billing system is currently unavailable. Please try again shortly."
        };

        return new BillingException(failure, message, errors, cause);
    }
}
