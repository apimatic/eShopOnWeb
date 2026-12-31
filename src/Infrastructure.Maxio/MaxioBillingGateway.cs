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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> over the Maxio Advanced Billing SDK. No SDK type or exception leaves
/// this class.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;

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

    public Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        CallAsync("list plans", isWrite: false, async () =>
        {
            var familyHandle = _settings.ProductFamilyHandle!;
            var plans = new List<SubscriptionPlan>();
            var truncated = false;

            for (var page = 1; ; page++)
            {
                var products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + familyHandle,
                        Page = page,
                        PerPage = PlansPerPage
                    },
                    cancellationToken: cancellationToken);

                plans.AddRange(products
                    .Select(response => response.Product)
                    .Where(product => product.ArchivedAt is null && !string.IsNullOrEmpty(product.Handle))
                    .Select(ToPlan));

                if (products.Count < PlansPerPage)
                {
                    break;
                }

                if (page == MaxPlanPages)
                {
                    truncated = true;
                    _logger.LogWarning("Product family {ProductFamily} has more plans than were read", familyHandle);
                    break;
                }
            }

            return new SubscriptionPlanCatalog(familyHandle,
                plans.OrderBy(p => p.PriceInCents).ToList(), truncated);
        });

    public Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken) =>
        CallAsync<int?>("find customer", isWrite: false, async () =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: cancellationToken);
                return response.Customer.Id ?? throw Unreadable("find customer", isWrite: false);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public Task<int> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken) =>
        CallAsync("create customer", isWrite: true, async () =>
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
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);
            return response.Customer.Id ?? throw Unreadable("create customer", isWrite: true);
        });

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken) =>
        CallAsync<IReadOnlyList<CustomerSubscription>>("list subscriptions", isWrite: false, async () =>
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);

            return responses
                .Select(response => response.Subscription)
                .OfType<Subscription>()
                .Select(s => ToSubscription(s, "list subscriptions", isWrite: false))
                .ToList();
        });

    public Task<CustomerSubscription?> FindSubscriptionAsync(string subscriptionReference,
        CancellationToken cancellationToken) =>
        CallAsync<CustomerSubscription?>("find subscription", isWrite: false, async () =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = subscriptionReference },
                    cancellationToken: cancellationToken);
                return response.Subscription is { } subscription
                    ? ToSubscription(subscription, "find subscription", isWrite: false)
                    : null;
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle,
        string subscriptionReference, CancellationToken cancellationToken) =>
        CallAsync("create subscription", isWrite: true, async () =>
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        // No payment details are collected, so bill by invoice. With the default
                        // (automatic) collection Maxio tries to charge the first period at signup
                        // and refuses because there is nothing to charge.
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = planHandle,
                            Reference = subscriptionReference,
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            return response.Subscription is { } subscription
                ? ToSubscription(subscription, "create subscription", isWrite: true)
                : throw Unreadable("create subscription", isWrite: true);
        });

    /// <summary>The one place SDK failures become <see cref="BillingException"/>.</summary>
    private async Task<T> CallAsync<T>(string operation, bool isWrite, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var reasons = ex.Error.TryGetErrorListResponseModel(out var body) ? body.Errors : null;
            throw FromStatus(operation, isWrite, ex, reasons);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            _logger.LogError(ex, "Maxio {Operation} returned a response that could not be read", operation);
            throw Unreadable(operation, isWrite, ex);
        }
        catch (ApiException ex)
        {
            throw FromStatus(operation, isWrite, ex, reasons: null);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Maxio {Operation} got no response", operation);
            throw new BillingException(BillingErrorKind.Unavailable, "The billing system could not be reached.",
                outcomeUnknown: isWrite, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials could not be applied for {Operation}", operation);
            throw new BillingException(BillingErrorKind.Misconfigured, "Billing is not available right now.",
                innerException: ex);
        }
        catch (OperationCanceledException ex) when (isWrite)
        {
            _logger.LogError(ex, "Maxio {Operation} was cut off before it answered", operation);
            throw new BillingException(BillingErrorKind.Unavailable, "The billing system did not respond in time.",
                outcomeUnknown: true, ex);
        }
    }

    private BillingException FromStatus(string operation, bool isWrite, ApiException ex,
        IReadOnlyList<string>? reasons)
    {
        var status = (int)ex.StatusCode;

        if (status is 401 or 403)
        {
            _logger.LogError("Maxio refused our credentials on {Operation} ({Status})", operation, status);
            return new BillingException(BillingErrorKind.Misconfigured, "Billing is not available right now.",
                innerException: ex);
        }

        // Lookups that may legitimately miss handle 404 themselves; here it means wrong site or catalog.
        if (status == 404)
        {
            _logger.LogError("Maxio {Operation} returned 404: check Maxio:Subdomain, Maxio:BaseUrl and Maxio:ProductFamilyHandle",
                operation);
            return new BillingException(BillingErrorKind.Misconfigured, "Billing is not available right now.",
                innerException: ex);
        }

        if (status is 408 or 425 or 429)
        {
            _logger.LogWarning("Maxio {Operation} was not processed ({Status})", operation, status);
            return new BillingException(BillingErrorKind.Unavailable,
                "The billing system is busy. Please try again shortly.", innerException: ex);
        }

        if (status is >= 400 and < 500)
        {
            var detail = reasons is { Count: > 0 } ? " " + string.Join(" ", reasons) : string.Empty;
            _logger.LogWarning("Maxio rejected {Operation} ({Status}):{Detail}", operation, status, detail);
            return new BillingException(BillingErrorKind.Rejected,
                "The billing system rejected the request." + detail, innerException: ex);
        }

        _logger.LogError("Maxio {Operation} failed ({Status})", operation, status);
        return new BillingException(BillingErrorKind.Unavailable, "The billing system reported an error.",
            outcomeUnknown: isWrite, ex);
    }

    private static BillingException Unreadable(string operation, bool isWrite, Exception? cause = null) =>
        new(BillingErrorKind.Unavailable, $"The billing system's reply to '{operation}' could not be read.",
            outcomeUnknown: isWrite, cause);

    private static SubscriptionPlan ToPlan(Product product) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        product.Description,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit?.Value,
        product.RequireCreditCard ?? false);

    private static CustomerSubscription ToSubscription(Subscription subscription, string operation, bool isWrite) =>
        new(
            subscription.Id ?? throw Unreadable(operation, isWrite),
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.Product?.ProductFamily?.Handle,
            // The price this subscriber pays, which can differ from the plan's current list price.
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            subscription.State?.Value ?? "unknown",
            IsLive(subscription.State),
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt);

    /// <summary>A missing or unrecognised state counts as live, so it can never lead to a duplicate.</summary>
    private static bool IsLive(SubscriptionState? state) =>
        state is null || !(state == SubscriptionState.Canceled
                           || state == SubscriptionState.Expired
                           || state == SubscriptionState.FailedToCreate
                           || state == SubscriptionState.TrialEnded);
}
