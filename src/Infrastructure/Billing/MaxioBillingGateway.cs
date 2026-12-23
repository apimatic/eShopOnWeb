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
/// The only class that talks to the Maxio Advanced Billing SDK. Every SDK failure leaves here as a
/// <see cref="BillingProviderException"/> with a caller-safe message; no SDK type crosses this boundary.
/// </summary>
public sealed class MaxioBillingGateway : ISubscriptionBillingGateway
{
    /// <summary>The largest page Maxio serves for a product list.</summary>
    internal const int PlansPageSize = 200;

    /// <summary>A bound on the plan read that does not depend on the provider ever returning a short page.</summary>
    internal const int MaxPlanPages = 10;

    /// <summary>
    /// Neither write may be resent by the SDK: a second POST could create a second customer or a second
    /// subscription. An unanswered write is settled by re-reading, never by sending it again.
    /// </summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken)
    {
        const string operation = "list plans";

        // Ids are reassigned when a site is re-seeded; the handle is the stable way to address the family.
        var familyId = "handle:" + _settings.Value.ProductFamilyHandle!.Trim();
        var plans = new List<SubscriptionPlan>();
        var isTruncated = false;

        for (var page = 1; ; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = page,
                        PerPage = PlansPageSize
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: _ => ProductFamilyNotFound(ex),
                    otherwise: _ => FromStatus(ex, operation));
            }
            catch (ResponseDeserializationException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // A 404 whose body is not the shape the SDK expects is still "no such family".
                throw ProductFamilyNotFound(ex);
            }
            catch (SdkException ex)
            {
                throw Translate(ex, operation);
            }

            foreach (var item in items)
            {
                var product = item?.Product;
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value,
                    product.RequireCreditCard ?? false));
            }

            if (items.Count < PlansPageSize)
            {
                break; // a short page is the last page
            }

            if (page >= MaxPlanPages)
            {
                isTruncated = true; // still full at the cap: there may be more we did not read
                _logger.LogWarning("The Maxio plan list was cut off after {Pages} pages of {PageSize}; the result is marked truncated.",
                    MaxPlanPages, PlansPageSize);
                break;
            }
        }

        return new SubscriptionPlanList(plans, isTruncated);
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "look up customer";

        CustomerResponse response;
        try
        {
            response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // The one and only answer that means "no such customer". Anything else - another status, an
            // unreadable body, no answer at all - is a failure, and a failure must never lead to a create.
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, operation);
        }

        return ToCustomer(response, reference, operation);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        const string operation = "create customer";

        CustomerResponse response;
        try
        {
            response = await _client.Customers.CreateCustomer(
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
                SendOnce,
                cancellationToken);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw ex.Error.Match(
                onCustomerErrorResponseModel: body => FromStatus(ex, operation, DescribeCustomerErrors(body)),
                otherwise: _ => FromStatus(ex, operation));
        }
        catch (SdkException ex)
        {
            throw Translate(ex, operation);
        }

        var created = ToCustomer(response, customer.Reference, operation);
        _logger.LogInformation("Created Maxio customer {CustomerId}.", created.Id);
        return created;
    }

    public async Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, long customerId, CancellationToken cancellationToken)
    {
        const string operation = "look up subscription";

        SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            // 404 is this operation's declared "no such subscription"; every other status is a failure.
            var failure = ex.Error.Match<BillingProviderException?>(
                onNoContent: _ => null,
                otherwise: _ => FromStatus(ex, operation));
            if (failure is null)
            {
                return null;
            }

            throw failure;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, operation);
        }

        return ToSubscription(response.Subscription, reference, customerId, operation);
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(NewBillingSubscription subscription, CancellationToken cancellationToken)
    {
        const string operation = "create subscription";

        SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = subscription.ProductHandle,
                            CustomerId = ToProviderId(subscription.CustomerId),
                            Reference = subscription.Reference,
                            // This API never captures a card. Maxio's default ("automatic") charges the
                            // first period immediately and refuses the signup when no payment method is
                            // on file; "remittance" bills the same plan by invoice instead.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                SendOnce,
                cancellationToken);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onErrorListResponseModel: body => FromStatus(ex, operation, body.Errors),
                otherwise: _ => FromStatus(ex, operation));
        }
        catch (SdkException ex)
        {
            throw Translate(ex, operation);
        }

        // A success without a readable subscription is not a failure: the subscription may exist.
        // InvalidResponse with a 2xx status tells the caller the outcome is unknown and must be re-read.
        var created = ToSubscription(response.Subscription, subscription.Reference, subscription.CustomerId, operation);
        _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId}.", created.Id, subscription.CustomerId);
        return created;
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        const string operation = "list customer subscriptions";

        IReadOnlyList<SubscriptionResponse> items;
        try
        {
            items = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = ToProviderId(customerId) },
                cancellationToken: cancellationToken);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, operation);
        }

        return items
            .Select(item => item?.Subscription)
            .Where(s => s?.Id is not null)
            .Select(s => Map(s!))
            .ToList();
    }

    private static BillingCustomer ToCustomer(CustomerResponse response, string expectedReference, string operation)
    {
        var customer = response.Customer;
        if (customer?.Id is null || !string.Equals(customer.Reference, expectedReference, StringComparison.Ordinal))
        {
            // Never accept a record as "ours" unless it carries exactly the reference we asked for.
            throw UnexpectedSuccessBody(operation);
        }

        return new BillingCustomer(customer.Id.Value, expectedReference);
    }

    private static BillingSubscription ToSubscription(Subscription? subscription, string expectedReference, long expectedCustomerId, string operation)
    {
        if (subscription?.Id is null ||
            !string.Equals(subscription.Reference, expectedReference, StringComparison.Ordinal) ||
            subscription.Customer?.Id != expectedCustomerId)
        {
            throw UnexpectedSuccessBody(operation);
        }

        return Map(subscription);
    }

    private static BillingSubscription Map(Subscription subscription)
    {
        var product = subscription.Product;
        return new BillingSubscription(
            Id: subscription.Id!.Value,
            Reference: subscription.Reference,
            // An open enum: a state this SDK version does not know still arrives as its wire value.
            State: subscription.State?.Value ?? "unknown",
            PlanHandle: product?.Handle,
            PlanName: product?.Name,
            PriceInCents: subscription.ProductPriceInCents ?? product?.PriceInCents,
            Currency: subscription.Currency,
            Interval: product?.Interval,
            IntervalUnit: product?.IntervalUnit?.Value,
            // "Next assessment" is when Maxio will next try to bill; the period end is the fallback.
            NextBillingAt: subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt: subscription.CurrentPeriodEndsAt,
            ActivatedAt: subscription.ActivatedAt,
            CreatedAt: subscription.CreatedAt);
    }

    private static int ToProviderId(long id) => checked((int)id);

    private static IReadOnlyList<string> DescribeCustomerErrors(CustomerErrorResponseModel body)
    {
        if (body.Errors is null)
        {
            return Array.Empty<string>();
        }

        return body.Errors.Match(
            onCustomerError: error => string.IsNullOrWhiteSpace(error.Customer)
                ? Array.Empty<string>()
                : new[] { error.Customer },
            onListOfString: errors => errors,
            otherwise: _ => (IReadOnlyList<string>)Array.Empty<string>());
    }

    // ---- failure translation: one ladder, used by every operation ---------------------------------

    private BillingProviderException Translate(SdkException ex, string operation)
    {
        switch (ex)
        {
            case ResponseDeserializationException unreadable when (int)unreadable.StatusCode is >= 200 and < 300:
                // The provider said yes but the body did not match. For a write the outcome is unknown.
                _logger.LogError(ex, "Maxio {Operation}: {Method} {Path} returned {StatusCode} with a body that could not be read.",
                    operation, ex.Method, PathOf(ex), (int)unreadable.StatusCode);
                return new BillingProviderException(BillingFailureKind.InvalidResponse,
                    "The billing provider returned a response that could not be processed.",
                    (int)unreadable.StatusCode, innerException: ex);

            case ApiException answered:
                // Typed errors whose body is not needed, raw errors, and error bodies that could not be
                // read all still carry the status - and the status is what decides whose fault it is.
                return FromStatus(answered, operation);

            case SdkTimeoutException timeout:
                _logger.LogError(ex, "Maxio {Operation}: {Method} {Path} got no answer within {Timeout}.",
                    operation, ex.Method, PathOf(ex), timeout.Timeout);
                return new BillingProviderException(BillingFailureKind.Timeout,
                    "The billing provider did not answer in time. Try again shortly.", innerException: ex);

            case SdkConnectionException:
                _logger.LogError(ex, "Maxio {Operation}: {Method} {Path} could not be completed (connection failure).",
                    operation, ex.Method, PathOf(ex));
                return new BillingProviderException(BillingFailureKind.Unavailable,
                    "The billing provider could not be reached. Try again shortly.", innerException: ex);

            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {Operation}: the API credential could not be applied. Check {Key}.",
                    operation, $"{MaxioSettings.SectionName}:{nameof(MaxioSettings.ApiKey)}");
                return Misconfigured(null, ex);

            default:
                _logger.LogError(ex, "Maxio {Operation}: unexpected SDK failure.", operation);
                return new BillingProviderException(BillingFailureKind.Unavailable,
                    "The billing provider is unavailable. Try again shortly.", innerException: ex);
        }
    }

    private BillingProviderException FromStatus(ApiException ex, string operation, IReadOnlyList<string>? providerErrors = null)
    {
        var status = (int)ex.StatusCode;
        var errors = providerErrors?.Where(e => !string.IsNullOrWhiteSpace(e)).ToList() ?? new List<string>();

        switch (status)
        {
            case 401 or 403:
                // Our credentials, not the shopper's: never passed through as their 401.
                _logger.LogError(ex, "Maxio {Operation}: {Method} {Path} returned {StatusCode}. The configured API key was refused; check {Key}.",
                    operation, ex.Method, PathOf(ex), status, $"{MaxioSettings.SectionName}:{nameof(MaxioSettings.ApiKey)}");
                return Misconfigured(status, ex);

            case 408:
                _logger.LogError(ex, "Maxio {Operation}: {Method} {Path} returned {StatusCode}.", operation, ex.Method, PathOf(ex), status);
                return new BillingProviderException(BillingFailureKind.Timeout,
                    "The billing provider did not answer in time. Try again shortly.", status, innerException: ex);

            case 429:
                // Our quota, not the shopper's.
                _logger.LogError(ex, "Maxio {Operation}: {Method} {Path} returned {StatusCode} (rate limited).", operation, ex.Method, PathOf(ex), status);
                return new BillingProviderException(BillingFailureKind.Unavailable,
                    "The billing provider is busy. Try again shortly.", status, innerException: ex);

            case 400 or 409 or 422:
                _logger.LogWarning("Maxio {Operation}: {Method} {Path} was rejected with {StatusCode}: {ProviderErrors}",
                    operation, ex.Method, PathOf(ex), status, string.Join("; ", errors));
                return new BillingProviderException(BillingFailureKind.Rejected,
                    errors.Count > 0
                        ? "The billing provider rejected the request: " + string.Join("; ", errors)
                        : "The billing provider rejected the request.",
                    status, errors, ex);

            case >= 500:
                _logger.LogError(ex, "Maxio {Operation}: {Method} {Path} returned {StatusCode}.", operation, ex.Method, PathOf(ex), status);
                return new BillingProviderException(BillingFailureKind.Unavailable,
                    "The billing provider is unavailable. Try again shortly.", status, innerException: ex);

            default:
                // A status nobody mapped is an unknown, not something the shopper did wrong.
                _logger.LogError(ex, "Maxio {Operation}: {Method} {Path} returned unexpected status {StatusCode}.", operation, ex.Method, PathOf(ex), status);
                return new BillingProviderException(BillingFailureKind.InvalidResponse,
                    "The billing provider returned an unexpected response.", status, innerException: ex);
        }
    }

    private BillingProviderException ProductFamilyNotFound(ApiException ex)
    {
        _logger.LogError(ex, "Maxio returned 404 for the configured product family. Check {Key}.",
            $"{MaxioSettings.SectionName}:{nameof(MaxioSettings.ProductFamilyHandle)}");
        return Misconfigured((int)ex.StatusCode, ex);
    }

    private static BillingProviderException Misconfigured(int? status, Exception inner) =>
        new(BillingFailureKind.Misconfigured,
            "Subscription billing is not available right now.", status, innerException: inner);

    private static BillingProviderException UnexpectedSuccessBody(string operation) =>
        // 200: the provider answered successfully, so after a write the outcome is unknown, not refused.
        new(BillingFailureKind.InvalidResponse,
            "The billing provider returned a response that could not be processed.", (int)HttpStatusCode.OK,
            innerException: new InvalidOperationException($"Maxio '{operation}' succeeded but the record returned was missing or did not match what was asked for."));

    /// <summary>The path only: the query carries the reference being looked up and is left out of logs.</summary>
    private static string PathOf(SdkException ex) => ex.RequestUri?.AbsolutePath ?? "(unknown)";
}
