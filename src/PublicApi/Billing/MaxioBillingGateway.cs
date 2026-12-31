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

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Maxio Advanced Billing implementation of <see cref="IBillingGateway"/>.</summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 5;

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

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        ExecuteAsync("list plans", isWrite: false, async () =>
        {
            var plans = new List<SubscriptionPlan>();
            var truncated = true;

            for (var page = 1; page <= MaxPlanPages && truncated; page++)
            {
                IReadOnlyList<ProductResponse> products;
                try
                {
                    products = await _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                            Page = page,
                            PerPage = PlanPageSize
                        },
                        cancellationToken: cancellationToken);
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    _logger.LogError(ex, "The product family configured in Maxio:ProductFamilyHandle was not found.");
                    throw new BillingException(BillingError.Misconfigured, "Subscription plans are not available.", ex);
                }

                plans.AddRange(products
                    .Select(response => response.Product)
                    .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
                    .Select(ToPlan));
                truncated = products.Count >= PlanPageSize;
            }

            if (truncated)
            {
                _logger.LogWarning("Stopped reading plans after {Pages} pages.", MaxPlanPages);
            }

            return new PlanCatalog(plans.OrderBy(p => p.PriceInCents).ToList(), truncated);
        }, cancellationToken);

    public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        ExecuteAsync<BillingCustomer?>("read customer", isWrite: false, async () =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: cancellationToken);
                return ToCustomer(response.Customer, reference, isWrite: false);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, cancellationToken);

    public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken) =>
        ExecuteAsync("create customer", isWrite: true, async () =>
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
                // Never resent by the SDK: an unknown result is settled by reading the reference back.
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);
            return ToCustomer(response.Customer, customer.Reference, isWrite: true);
        }, cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken) =>
        ExecuteAsync<IReadOnlyList<CustomerSubscription>>("list subscriptions", isWrite: false, async () =>
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);
            return responses
                .Select(response => ToSubscription(response.Subscription))
                .OfType<CustomerSubscription>()
                .ToList();
        }, cancellationToken);

    public Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference,
        CancellationToken cancellationToken) =>
        ExecuteAsync("create subscription", isWrite: true, async () =>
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
                            // No card is captured here, so Maxio invoices the shopper. Its default, automatic
                            // collection, refuses a paid signup that has no payment method on file.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                // Never resent by the SDK: an unknown result is settled by reading the reference back.
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            return ToSubscription(response.Subscription)
                ?? throw new BillingException(BillingError.ProviderFailure,
                    "The billing system did not describe the new subscription.", outcomeUnknown: true);
        }, cancellationToken);

    public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        ExecuteAsync<CustomerSubscription?>("find subscription", isWrite: false, async () =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: cancellationToken);
                return ToSubscription(response.Subscription);
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, cancellationToken);

    /// <summary>
    /// The one place SDK failures become <see cref="BillingException"/>. For writes it also decides whether
    /// the call may have taken effect despite failing.
    /// </summary>
    private async Task<T> ExecuteAsync<T>(string operation, bool isWrite, Func<Task<T>> call,
        CancellationToken cancellationToken)
    {
        try
        {
            return await call();
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var errors = ex.Error.TryGetErrorListResponseModel(out var body)
                ? body.Errors
                : Array.Empty<string>();
            throw FromStatus(operation, ex, isWrite, errors);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            _logger.LogError(ex, "Maxio {Operation} returned a success response that could not be read.", operation);
            throw new BillingException(BillingError.ProviderFailure,
                "The billing system returned a response that could not be processed.", ex, outcomeUnknown: isWrite);
        }
        catch (ApiException ex)
        {
            throw FromStatus(operation, ex, isWrite, Array.Empty<string>());
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Maxio {Operation} got no response.", operation);
            throw new BillingException(BillingError.Unavailable,
                "The billing system could not be reached. Please try again.", ex, outcomeUnknown: isWrite);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials could not be applied.");
            throw new BillingException(BillingError.Misconfigured, "Billing is not configured correctly.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} failed.", operation);
            throw new BillingException(BillingError.ProviderFailure,
                "The billing system request failed.", ex, outcomeUnknown: isWrite);
        }
        catch (OperationCanceledException ex) when (isWrite && cancellationToken.IsCancellationRequested)
        {
            // Our time budget ran out while the write was on the wire.
            throw new BillingException(BillingError.Unavailable,
                "The billing system did not answer in time.", ex, outcomeUnknown: true);
        }
    }

    private BillingException FromStatus(string operation, ApiException ex, bool isWrite,
        IReadOnlyList<string> errors)
    {
        var status = (int)ex.StatusCode;
        var detail = errors.Count == 0 ? string.Empty : " " + string.Join(" ", errors);

        switch (status)
        {
            case 401 or 403:
                _logger.LogError("Maxio {Operation} was refused with HTTP {Status}. Check Maxio:ApiKey and the site.",
                    operation, status);
                return new BillingException(BillingError.Misconfigured, "Billing is not configured correctly.", ex);
            case 422:
                _logger.LogWarning("Maxio {Operation} was rejected:{Errors}", operation, detail);
                return new BillingException(BillingError.Rejected, "The billing system rejected the request." + detail, ex);
            case 429:
                _logger.LogWarning("Maxio {Operation} was rate limited.", operation);
                return new BillingException(BillingError.Unavailable,
                    "The billing system is busy. Please try again.", ex);
            case 408 or >= 500:
                _logger.LogError("Maxio {Operation} failed with HTTP {Status}.", operation, status);
                return new BillingException(BillingError.Unavailable,
                    "The billing system is unavailable. Please try again.", ex, outcomeUnknown: isWrite);
            default:
                _logger.LogError("Maxio {Operation} returned unexpected HTTP {Status}.", operation, status);
                return new BillingException(BillingError.ProviderFailure, "The billing system request failed.", ex);
        }
    }

    private static BillingCustomer ToCustomer(Customer customer, string reference, bool isWrite) =>
        customer.Id is int id
            ? new BillingCustomer(id, reference)
            : throw new BillingException(BillingError.ProviderFailure,
                "The billing system did not identify the customer.", outcomeUnknown: isWrite);

    private static SubscriptionPlan ToPlan(Product product) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        product.Description,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit?.Value);

    private static CustomerSubscription? ToSubscription(Subscription? subscription)
    {
        if (subscription?.Id is not int id)
        {
            return null;
        }

        var state = subscription.State;
        var hasEnded = state is not null
            && (state == SubscriptionState.Canceled
                || state == SubscriptionState.Expired
                || state == SubscriptionState.FailedToCreate
                || state == SubscriptionState.TrialEnded);

        return new CustomerSubscription(
            id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            state?.Value ?? "unknown",
            hasEnded ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt,
            subscription.Reference,
            hasEnded);
    }
}
