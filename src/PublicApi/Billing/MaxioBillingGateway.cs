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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Maxio = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing as the billing system of record. This is the only place that knows the
/// SDK: every SDK failure leaves here as a <see cref="BillingException"/>.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 10;

    // Creates are never re-sent by the SDK; an unclear outcome is settled by re-reading instead.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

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
        ReadAsync("ListPlans", async () =>
        {
            var handle = _options.ProductFamilyHandle!;
            try
            {
                return await ReadPlansAsync($"handle:{handle}", cancellationToken);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Fall back to the numeric id in case the handle form is not accepted in the path.
                var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(),
                    cancellationToken: cancellationToken);
                var id = families.Select(f => f.ProductFamily)
                    .FirstOrDefault(f => f?.Handle == handle)?.Id;
                if (id is null)
                {
                    _logger.LogError("Maxio has no product family with handle {Handle} (Maxio:ProductFamilyHandle)", handle);
                    throw new BillingException(BillingFailure.Unavailable, "Subscription plans are not available.", ex);
                }

                return await ReadPlansAsync(id.Value.ToString(), cancellationToken);
            }
        });

    public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync<BillingCustomer?>("ReadCustomerByReference", async () =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: cancellationToken);
                return new BillingCustomer(RequireId(response.Customer.Id, "customer", isWrite: false), reference);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken) =>
        WriteAsync("CreateCustomer", async () =>
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new Maxio.CreateCustomerRequest
                    {
                        Customer = new Maxio.CreateCustomer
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
            return new BillingCustomer(RequireId(response.Customer.Id, "customer", isWrite: true), customer.Reference);
        });

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<CustomerSubscription>>("ListCustomerSubscriptions", async () =>
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);
            return responses
                .Where(r => r.Subscription is not null)
                .Select(r => Map(r.Subscription!, isWrite: false))
                .ToList();
        });

    public Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference,
        CancellationToken cancellationToken) =>
        WriteAsync("CreateSubscription", async () =>
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new Maxio.CreateSubscriptionRequest
                    {
                        Subscription = new Maxio.CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = planHandle,
                            Reference = reference,
                            // No card is captured, so the customer is billed by invoice.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                SendOnce,
                cancellationToken);
            return response.Subscription is { } subscription
                ? Map(subscription, isWrite: true)
                : throw Unconfirmed();
        });

    public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync<CustomerSubscription?>("FindSubscription", async () =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: cancellationToken);
                return response.Subscription is { } subscription ? Map(subscription, isWrite: false) : null;
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    private async Task<PlanCatalog> ReadPlansAsync(string productFamilyId, CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        var truncated = true;

        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = productFamilyId,
                    Page = page,
                    PerPage = PageSize
                },
                cancellationToken: cancellationToken);

            plans.AddRange(products
                .Select(p => p.Product)
                .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents,
                    p.Interval, p.IntervalUnit?.Value)));

            if (products.Count < PageSize)
            {
                truncated = false;
                break;
            }
        }

        return new PlanCatalog(plans.OrderBy(p => p.PriceInCents).ToList(), truncated);
    }

    private static CustomerSubscription Map(Maxio.Subscription subscription, bool isWrite)
    {
        var state = subscription.State;
        var isEnded = state == SubscriptionState.Canceled
            || state == SubscriptionState.Expired
            || state == SubscriptionState.FailedToCreate
            || state == SubscriptionState.TrialEnded;

        return new CustomerSubscription(
            RequireId(subscription.Id, "subscription", isWrite),
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            state?.Value,
            isEnded,
            isEnded ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt);
    }

    private static int RequireId(int? id, string what, bool isWrite) =>
        id ?? throw (isWrite
            ? Unconfirmed()
            : new BillingException(BillingFailure.Unavailable, $"The billing provider returned a {what} without an id."));

    private static BillingException Unconfirmed(Exception? inner = null) =>
        new(BillingFailure.OutcomeUnknown, "The billing provider did not confirm the request.", inner);

    private Task<T> ReadAsync<T>(string operation, Func<Task<T>> call) => CallAsync(operation, isWrite: false, call);

    private Task<T> WriteAsync<T>(string operation, Func<Task<T>> call) => CallAsync(operation, isWrite: true, call);

    private async Task<T> CallAsync<T>(string operation, bool isWrite, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var messages = ex.Error.TryGetErrorListResponseModel(out var body) ? body.Errors : null;
            throw FromStatus(operation, isWrite, ex, messages);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var messages = ex.Error.TryGetCustomerErrorResponseModel(out var body) ? MessagesOf(body) : null;
            throw FromStatus(operation, isWrite, ex, messages);
        }
        catch (ApiException ex)
        {
            // Untyped errors, and bodies that did not match their declared type.
            throw FromStatus(operation, isWrite, ex, messages: null);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} got no usable response", operation);
            throw isWrite
                ? Unconfirmed(ex)
                : new BillingException(BillingFailure.Unavailable, "The billing provider cannot be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} could not be authenticated; check Maxio:ApiKey", operation);
            throw new BillingException(BillingFailure.Unavailable, "The billing provider is not available.", ex);
        }
        catch (OperationCanceledException ex) when (isWrite)
        {
            _logger.LogError("Maxio {Operation} was cancelled before it was confirmed", operation);
            throw Unconfirmed(ex);
        }
    }

    private BillingException FromStatus(string operation, bool isWrite, ApiException ex,
        IReadOnlyList<string>? messages)
    {
        var status = (int)ex.StatusCode;
        var detail = messages is { Count: > 0 } ? string.Join(" ", messages) : null;

        if (status is 401 or 403)
        {
            _logger.LogError("Maxio {Operation} returned {Status}; check Maxio:ApiKey and Maxio:Subdomain", operation, status);
            return new BillingException(BillingFailure.Unavailable, "The billing provider is not available.", ex);
        }

        // A success that cannot be read, a server error or a request timeout: a write may have happened.
        if (status is < 300 or 408 or >= 500)
        {
            _logger.LogError("Maxio {Operation} failed with status {Status}", operation, status);
            return isWrite
                ? Unconfirmed(ex)
                : new BillingException(BillingFailure.Unavailable, "The billing provider is not available.", ex);
        }

        _logger.LogWarning("Maxio {Operation} was refused with status {Status}: {Detail}", operation, status, detail);

        if (isWrite && status != 429)
        {
            return new BillingException(BillingFailure.Rejected,
                detail is null ? "The billing provider rejected the request." : $"The billing provider rejected the request: {detail}",
                ex);
        }

        return new BillingException(BillingFailure.Unavailable, "The billing provider is not available.", ex);
    }

    private static IReadOnlyList<string>? MessagesOf(Maxio.CustomerErrorResponseModel body)
    {
        if (body.Errors is null)
        {
            return null;
        }

        if (body.Errors.TryGetListOfString(out var list))
        {
            return list;
        }

        return body.Errors.TryGetCustomerError(out var error) && error.Customer is not null
            ? [error.Customer]
            : null;
    }
}
