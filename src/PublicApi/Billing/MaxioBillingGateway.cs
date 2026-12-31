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
/// Maxio Advanced Billing as the billing provider. No SDK type or exception leaves this class.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;

    /// <summary>The most one read may take, retries included.</summary>
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Writes are sent once: neither operation takes an idempotency key, so a resend could create a second record.
    /// </summary>
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(20) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken) =>
        ReadAsync("list subscription plans", async token =>
        {
            var plans = new List<SubscriptionPlan>();
            var truncated = false;

            for (var page = 1; ; page++)
            {
                var products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_options.ProductFamilyHandle}",
                        Page = page,
                        PerPage = PlanPageSize
                    },
                    cancellationToken: token);

                // A product without a handle cannot be subscribed to by handle.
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
                    break;
                }
            }

            return new PlanCatalog(plans, truncated);
        }, cancellationToken);

    public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync<BillingCustomer?>("find customer", async token =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: token);

                return ToCustomer(response.Customer, reference);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, cancellationToken);

    public Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber) =>
        WriteAsync("create customer", async () =>
        {
            var response = await _client.Customers.CreateCustomer(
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
                WriteOnce,
                CancellationToken.None);

            return ToCustomer(response.Customer, subscriber.Reference);
        });

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<CustomerSubscription>>("list customer subscriptions", async token =>
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token);

            return responses
                .Select(response => response.Subscription)
                .OfType<Subscription>()
                .Select(ToSubscription)
                .ToList();
        }, cancellationToken);

    public Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference) =>
        WriteAsync("create subscription", async () =>
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            // No card is captured, so the provider invoices instead of charging one.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                WriteOnce,
                CancellationToken.None);

            return response.Subscription is { } subscription
                ? ToSubscription(subscription)
                : throw new BillingException(BillingFailure.OutcomeUnknown,
                    "The billing provider did not return the subscription it was asked to create.");
        });

    public Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken) =>
        ReadAsync<CustomerSubscription?>("find subscription", async token =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: token);

                return response.Subscription is { } subscription ? ToSubscription(subscription) : null;
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, cancellationToken);

    private async Task<T> ReadAsync<T>(string operation, Func<CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ReadBudget);

        try
        {
            return await read(budget.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio {Operation} exceeded {Budget}", operation, ReadBudget);
            throw Unavailable(ex);
        }
        catch (ApiException ex)
        {
            // Includes a body that could not be read (ResponseDeserializationException).
            _logger.LogError("Maxio {Operation} failed with status {Status} ({ErrorType})",
                operation, (int)ex.StatusCode, ex.GetType().Name);

            // A read that is not found here means the configured product family or site is wrong.
            throw ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                ? Misconfigured(ex)
                : Unavailable(ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} could not authenticate", operation);
            throw Misconfigured(ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} got no usable response", operation);
            throw Unavailable(ex);
        }
    }

    /// <summary>
    /// Sorts write failures into those that certainly wrote nothing and those that may have.
    /// </summary>
    private async Task<T> WriteAsync<T>(string operation, Func<Task<T>> write)
    {
        try
        {
            return await write();
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var reasons = ReasonsFor(ex);
            _logger.LogWarning("Maxio {Operation} failed with status {Status} ({ErrorType}): {Reasons}",
                operation, status, ex.GetType().Name, string.Join("; ", reasons));

            if (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw Misconfigured(ex);
            }

            if (ex.StatusCode is HttpStatusCode.TooManyRequests)
            {
                throw Unavailable(ex);
            }

            if (status is >= 400 and < 500 && ex.StatusCode is not HttpStatusCode.RequestTimeout)
            {
                throw new BillingException(BillingFailure.Rejected,
                    "The billing provider refused the request.", ex, reasons);
            }

            throw Unknown(ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} could not authenticate", operation);
            throw Misconfigured(ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} got no usable response; it may have taken effect", operation);
            throw Unknown(ex);
        }
    }

    private static IReadOnlyList<string> ReasonsFor(ApiException exception)
    {
        switch (exception)
        {
            case ApiException<CreateSubscriptionError> ex
                when ex.Error.TryGetErrorListResponseModel(out var list):
                return list.Errors;

            case ApiException<CreateCustomerError> ex
                when ex.Error.TryGetCustomerErrorResponseModel(out var model) && model.Errors is { } errors:
                if (errors.TryGetListOfString(out var messages))
                {
                    return messages;
                }

                return errors.TryGetCustomerError(out var error) && error.Customer is { } message
                    ? new[] { message }
                    : Array.Empty<string>();

            default:
                return Array.Empty<string>();
        }
    }

    private static BillingCustomer ToCustomer(Customer customer, string reference) =>
        customer.Id is { } id
            ? new BillingCustomer(id, reference)
            : throw new BillingException(BillingFailure.OutcomeUnknown,
                "The billing provider returned a customer without an id.");

    private static CustomerSubscription ToSubscription(Subscription subscription) => new(
        subscription.Id,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        subscription.Currency,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit?.Value,
        subscription.State?.Value,
        subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        subscription.CreatedAt);

    private static BillingException Unavailable(Exception inner) =>
        new(BillingFailure.Unavailable, "The billing service is temporarily unavailable.", inner);

    private static BillingException Misconfigured(Exception inner) =>
        new(BillingFailure.Misconfigured, "The billing service is not available.", inner);

    private static BillingException Unknown(Exception inner) =>
        new(BillingFailure.OutcomeUnknown, "The billing service did not confirm the change.", inner);
}
