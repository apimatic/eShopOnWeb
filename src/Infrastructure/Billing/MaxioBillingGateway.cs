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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>The only class that talks to the Maxio SDK. It translates models and failures, and decides nothing.</summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlansPerPage = 200; // Maxio's maximum.
    private const int MaxPlanPages = 10;

    // A write is sent once. By default the SDK would resend a POST on 408, 425, 429 and 503.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    // A property of the site that does not change while we run. Racing first calls read the same value.
    private CollectionMethod? _cardlessCollectionMethod;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingGateway> logger)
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
            var request = new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                Page = page,
                PerPage = PlansPerPage
            };

            IReadOnlyList<ProductResponse> products;
            try
            {
                products = await _client.ProductFamilies.ListProductsForProductFamily(request, cancellationToken: cancellationToken);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogError("Maxio has no product family with the handle configured in Maxio:ProductFamilyHandle.");
                throw Misconfigured(ex);
            }
            catch (SdkException ex)
            {
                throw ReadFailure(ex, "list plans");
            }

            plans.AddRange(products
                .Select(p => p.Product)
                .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle) && p.PriceInCents is not null)
                .Select(ToPlan));

            if (products.Count < PlansPerPage)
            {
                return new SubscriptionPlanList(plans, IsTruncated: false);
            }
        }

        _logger.LogWarning("The plan catalog exceeds {MaxPlans} products; the plan list was cut short.", MaxPlanPages * PlansPerPage);
        return new SubscriptionPlanList(plans, IsTruncated: true);
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);
            return ToCustomer(response, reference) ?? throw Unusable("find customer");
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw ReadFailure(ex, "find customer");
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        const string operation = "create customer";
        var request = new CreateCustomerOperationRequest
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
        };

        try
        {
            var response = await _client.Customers.CreateCustomer(request, SendOnce, cancellationToken);
            return ToCustomer(response, subscriber.Reference) ?? throw OutcomeUnknown(null);
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.Error.TryGetCustomerErrorResponseModel(out var body))
        {
            IReadOnlyList<string> reasons = [];
            if (body.Errors?.TryGetListOfString(out var list) == true)
            {
                reasons = list;
            }
            else if (body.Errors?.TryGetCustomerError(out var error) == true && error.Customer is not null)
            {
                reasons = [error.Customer];
            }
            throw Rejected(ex, operation, reasons);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw WriteFailure(ex, operation);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken);
            return response
                .Select(r => ToSubscription(r.Subscription) ?? throw Unusable("list subscriptions"))
                .ToList();
        }
        catch (SdkException ex)
        {
            throw ReadFailure(ex, "list subscriptions");
        }
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken);
            return ToSubscription(response.Subscription) ?? throw Unusable("find subscription");
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw ReadFailure(ex, "find subscription");
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, SubscriptionPlan plan, string reference,
        CancellationToken cancellationToken)
    {
        const string operation = "create subscription";

        // Left to its default, Maxio charges a payment method on file, and refuses the subscription if there is none.
        var collectionMethod = plan.RequiresPaymentMethod ? null : await GetCardlessCollectionMethodAsync(cancellationToken);

        var request = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = plan.Handle,
                    PaymentCollectionMethod = collectionMethod,
                    Reference = reference
                }
            }
        };

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(request, SendOnce, cancellationToken);
            return ToSubscription(response.Subscription) ?? throw OutcomeUnknown(null);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var body))
        {
            throw Rejected(ex, operation, body.Errors);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw WriteFailure(ex, operation);
        }
    }

    /// <summary>Bills by invoice instead of charging a card. Which value means that depends on the site's invoicing architecture.</summary>
    private async Task<CollectionMethod> GetCardlessCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_cardlessCollectionMethod is { } known)
        {
            return known;
        }

        try
        {
            var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
            return _cardlessCollectionMethod = response.Site.RelationshipInvoicingEnabled == false
                ? CollectionMethod.Invoice
                : CollectionMethod.Remittance;
        }
        catch (SdkException ex)
        {
            // Maxio's current architecture is the best guess; if it is wrong, Maxio refuses the subscription.
            Log(ex, "read site");
            return CollectionMethod.Remittance;
        }
        catch (OperationCanceledException ex)
        {
            throw Unavailable(ex); // Nothing was written yet, so this must not look like a write in doubt.
        }
    }

    private static SubscriptionPlan ToPlan(Product product) => new(
        product.Handle!,
        string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name,
        product.Description,
        ToAmount(product.PriceInCents)!.Value,
        product.Interval,
        product.IntervalUnit?.Value,
        product.RequireCreditCard ?? false);

    private static BillingCustomer? ToCustomer(CustomerResponse response, string reference) =>
        response.Customer.Id is { } id ? new BillingCustomer(id, reference) : null;

    private static CustomerSubscription? ToSubscription(Subscription? subscription)
    {
        if (subscription?.Id is not { } id)
        {
            return null;
        }

        var isLive = !HasEnded(subscription.State);
        var cancelsAtPeriodEnd = subscription.CancelAtEndOfPeriod ?? false;

        return new CustomerSubscription(
            id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents),
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            subscription.State?.Value ?? "unknown",
            isLive,
            isLive && !cancelsAtPeriodEnd ? subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt : null,
            cancelsAtPeriodEnd);
    }

    // On-hold and suspended subscriptions can resume, and a state we do not know yet might too.
    private static bool HasEnded(SubscriptionState? state) =>
        state is not null
        && (state == SubscriptionState.Canceled
            || state == SubscriptionState.Expired
            || state == SubscriptionState.FailedToCreate
            || state == SubscriptionState.TrialEnded);

    private static decimal? ToAmount(long? cents) => cents / 100m;

    private BillingProviderException ReadFailure(SdkException ex, string operation)
    {
        var status = Log(ex, operation);
        return status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || ex is AuthSchemeException
            ? Misconfigured(ex)
            : Unavailable(ex);
    }

    /// <summary>Only an answer that proves nothing was written may be reported as anything but an unknown outcome.</summary>
    private BillingProviderException WriteFailure(Exception ex, string operation)
    {
        var status = Log(ex, operation);
        if (ex is AuthSchemeException)
        {
            return Misconfigured(ex);
        }

        return status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound => Misconfigured(ex),
            HttpStatusCode.TooManyRequests => Unavailable(ex),
            HttpStatusCode.RequestTimeout => OutcomeUnknown(ex),
            >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError => Rejected(ex, operation, []),
            _ => OutcomeUnknown(ex)
        };
    }

    private HttpStatusCode? Log(Exception ex, string operation)
    {
        var status = (ex as ApiException)?.StatusCode;
        var level = ex is AuthSchemeException or ResponseDeserializationException
            || status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? LogLevel.Error
                : LogLevel.Warning;

        // Not the exception's text: an unreadable or refused request may echo personal data.
        _logger.Log(level, "Maxio call '{Operation}' failed: {ExceptionType}, HTTP status {StatusCode}, cause {Cause}.",
            operation, ex.GetType().Name, (int?)status, ex.InnerException?.GetType().Name);
        return status;
    }

    private BillingProviderException Rejected(Exception ex, string operation, IReadOnlyList<string> reasons)
    {
        _logger.LogWarning("Maxio rejected '{Operation}' with {ReasonCount} reason(s).", operation, reasons.Count);
        return new BillingProviderException(BillingFailure.Rejected,
            reasons.Count > 0
                ? $"The billing provider rejected the request: {string.Join(" ", reasons)}"
                : "The billing provider rejected the request.",
            ex);
    }

    private static BillingProviderException Misconfigured(Exception ex) =>
        new(BillingFailure.Misconfigured, "Subscriptions are not available.", ex);

    private static BillingProviderException Unavailable(Exception ex) =>
        new(BillingFailure.Unavailable, "The billing provider is temporarily unavailable. Please try again later.", ex);

    private static BillingProviderException OutcomeUnknown(Exception? ex) =>
        new(BillingFailure.OutcomeUnknown, "The request was sent, but the billing provider did not confirm it.", ex);

    private BillingProviderException Unusable(string operation)
    {
        _logger.LogError("Maxio call '{Operation}' succeeded but returned an incomplete record.", operation);
        return new BillingProviderException(BillingFailure.Unavailable,
            "The billing provider is temporarily unavailable. Please try again later.");
    }
}
