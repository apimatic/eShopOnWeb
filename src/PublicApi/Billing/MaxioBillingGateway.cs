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
/// The only place that calls the Maxio SDK. Translates every SDK failure into a
/// <see cref="BillingException"/> with a message safe to return to API callers.
/// </summary>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 5;

    // Writes are never resent by the SDK: none of them takes an idempotency key.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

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
                        ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                        Page = page,
                        PerPage = PlansPerPage
                    },
                    cancellationToken: cancellationToken);

                plans.AddRange(products
                    .Select(p => p.Product)
                    .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
                    .Select(p => new SubscriptionPlan(
                        p.Handle!,
                        p.Name ?? p.Handle!,
                        p.Description,
                        p.PriceInCents,
                        p.Interval,
                        p.IntervalUnit?.Value)));

                if (products.Count < PlansPerPage) break;
                truncated = page == MaxPlanPages;
            }

            return new PlanCatalog(plans, truncated);
        });

    public Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync<int?>("find customer", async () =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: cancellationToken);

                return response.Customer.Id ?? throw Unreadable("find customer");
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public Task<int> CreateCustomerAsync(BillingCustomerDetails customer, CancellationToken cancellationToken) =>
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
                NoRetry,
                cancellationToken);

            return response.Customer.Id ?? throw OutcomeUnknown();
        });

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<CustomerSubscription>>("list subscriptions", async () =>
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);

            return response
                .Select(r => r.Subscription is null ? null : Map(r.Subscription))
                .OfType<CustomerSubscription>()
                .ToList();
        });

    public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync("find subscription", async () =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: cancellationToken);

                return response.Subscription is null ? null : Map(response.Subscription);
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference,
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
                            CustomerId = customerId,
                            ProductHandle = planHandle,
                            Reference = reference,
                            // No card is captured, so Maxio invoices the shopper. With the default
                            // (automatic) it rejects a paid plan that has no payment method on file.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                NoRetry,
                cancellationToken);

            var created = response.Subscription is null ? null : Map(response.Subscription);
            return created ?? throw OutcomeUnknown();
        });

    private static CustomerSubscription? Map(Subscription subscription) =>
        subscription.Id is not { } id
            ? null
            : new CustomerSubscription(
                id,
                subscription.Product?.Handle,
                subscription.Product?.Name,
                subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
                subscription.Currency,
                subscription.State?.Value,
                subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);

    /// <summary>Error boundary of the reads. A cancelled read is passed through.</summary>
    private async Task<T> ReadAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            // Includes a body that did not match the SDK model (ResponseDeserializationException).
            LogRefusal(operation, ex);
            throw Unavailable(ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio could not be reached: {Operation}", operation);
            throw Unavailable(ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials could not be applied: {Operation}", operation);
            throw Unavailable(ex);
        }
    }

    /// <summary>
    /// Error boundary of the writes. Anything that leaves it open whether Maxio acted is reported
    /// as <see cref="BillingFailure.OutcomeUnknown"/>.
    /// </summary>
    private async Task<T> WriteAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var errors = ex.Error.TryGetErrorListResponseModel(out var body) ? body.Errors : [];
            throw Rejected(operation, errors, ex);
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            throw Rejected(operation, CustomerErrors(ex.Error), ex);
        }
        catch (ApiException ex)
        {
            LogRefusal(operation, ex);
            var status = (int)ex.StatusCode;

            // A success or server error we cannot interpret may have been applied.
            if (status is < 400 or >= 500 or 408) throw OutcomeUnknown(ex);

            // Our credentials or our rate limit: the caller cannot fix these.
            if (status is 401 or 403 or 429) throw Unavailable(ex);

            throw Rejected(operation, [], ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Lost the connection to Maxio during a write: {Operation}", operation);
            throw OutcomeUnknown(ex);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning("Ran out of time waiting for Maxio during a write: {Operation}", operation);
            throw OutcomeUnknown(ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials could not be applied: {Operation}", operation);
            throw Unavailable(ex);
        }
    }

    private static IReadOnlyList<string> CustomerErrors(CreateCustomerError error)
    {
        if (!error.TryGetCustomerErrorResponseModel(out var body) || body.Errors is not { } errors) return [];
        if (errors.TryGetListOfString(out var list)) return list;
        return errors.TryGetCustomerError(out var single) && single.Customer is { } message ? [message] : [];
    }

    private void LogRefusal(string operation, ApiException exception)
    {
        var status = (int)exception.StatusCode;

        // Wrong key, or a configured catalog that does not exist: an operator has to act.
        var level = status is 401 or 403 or 404 ? LogLevel.Error : LogLevel.Warning;
        _logger.Log(level, "Maxio answered {Operation} with status {StatusCode} ({FailureType})",
            operation, status, exception.GetType().Name);
    }

    private BillingException Rejected(string operation, IReadOnlyList<string> errors, Exception inner)
    {
        var detail = errors.Count > 0 ? string.Join(" ", errors) : "No reason was given.";
        _logger.LogWarning("Maxio rejected {Operation}: {Errors}", operation, detail);
        return new BillingException(BillingFailure.Rejected, $"The billing system rejected the request. {detail}", inner);
    }

    private static BillingException Unavailable(Exception inner) =>
        new(BillingFailure.Unavailable, "The billing system is currently unavailable. Please try again later.", inner);

    private BillingException Unreadable(string operation)
    {
        _logger.LogError("Maxio returned an incomplete answer to {Operation}", operation);
        return new BillingException(BillingFailure.Unavailable,
            "The billing system returned a response that could not be processed.");
    }

    private static BillingException OutcomeUnknown(Exception? inner = null) =>
        new(BillingFailure.OutcomeUnknown,
            "The billing system did not confirm the request. Check your subscriptions before trying again.", inner);
}
