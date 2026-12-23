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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sdk = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.MaxioBilling;

/// <summary>
/// The one class that talks to Maxio Advanced Billing. Everything the SDK can raise is translated here, by
/// one ladder, into <see cref="BillingProviderException"/> with a caller-safe message — no SDK type, URL or
/// credential leaves this class. The caller's own cancellation is never caught.
/// </summary>
public sealed class MaxioSubscriptionBillingGateway : ISubscriptionBillingGateway
{
    /// <summary>Largest page the product listing serves.</summary>
    internal const int PlansPageSize = 200;

    /// <summary>Hard stop for the plan listing that does not depend on the provider signalling the end.</summary>
    internal const int MaxPlanPages = 5;

    // Both writes are POSTs. The SDK would resend a POST on 408/425/429/503; a resent create is a second
    // customer or subscription, so each write is sent exactly once and an unclear outcome is settled by the
    // caller re-reading on the reference (BillingProviderException.OutcomeUnknown).
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _productFamilyId;
    private readonly ILogger<MaxioSubscriptionBillingGateway> _logger;

    public MaxioSubscriptionBillingGateway(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingGateway> logger)
    {
        _client = client;
        _logger = logger;
        // The listing accepts "the product family's id or its handle prefixed with handle:". Handles are
        // stable across a site re-seed, numeric ids are not, so only the handle is ever configured.
        _productFamilyId = "handle:" + settings.Value.ProductFamilyHandle;
    }

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        const string operation = "list plans";
        var plans = new List<SubscriptionPlan>();
        var seenHandles = new HashSet<string>(StringComparer.Ordinal);
        var truncated = false;

        try
        {
            for (var page = 1; ; page++)
            {
                var items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = _productFamilyId,
                        Page = page,
                        PerPage = PlansPageSize,
                    },
                    cancellationToken: cancellationToken) ?? Array.Empty<Sdk.ProductResponse>();

                var added = 0;
                foreach (var item in items)
                {
                    var product = item?.Product;
                    // Archived products are not offered (whether the provider already leaves them out is
                    // not documented), and a product without a handle cannot be subscribed to by handle.
                    if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                    {
                        continue;
                    }

                    if (seenHandles.Add(product.Handle))
                    {
                        plans.Add(ToPlan(product));
                        added++;
                    }
                }

                if (items.Count < PlansPageSize)
                {
                    break; // a short page is the provider's end of the list
                }

                if (page >= MaxPlanPages || added == 0)
                {
                    // Page cap reached, or a full page that brought nothing new (paging is not advancing):
                    // stop, and say so in the result — the caller must not mistake this for the whole catalog.
                    truncated = true;
                    _logger.LogWarning(
                        "Maxio plan listing stopped after {Pages} page(s) of {PageSize}; the catalog returned is partial.",
                        page, PlansPageSize);
                    break;
                }
            }
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            throw ex.Error.Match(
                onString: _ => ProductFamilyNotFound(ex),
                otherwise: _ => Translate(ex, operation, isWrite: false, notFoundIsMisconfiguration: true));
        }
        catch (SdkException ex)
        {
            throw Translate(ex, operation, isWrite: false, notFoundIsMisconfiguration: true);
        }

        return new PlanCatalog(plans, truncated);
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "find customer by reference";
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return ToCustomer(response, operation, isWrite: false);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // ONLY a 404 is "no such customer". Any other status, and any unreadable reply, is a failure:
            // this lookup gates a create, so "could not read the answer" must never become "there is none".
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, operation, isWrite: false);
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        const string operation = "create customer";
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new Sdk.CreateCustomerRequest
                    {
                        Customer = new Sdk.CreateCustomer
                        {
                            FirstName = customer.FirstName,
                            LastName = customer.LastName,
                            Email = customer.Email,
                            // The write's real idempotency key: Maxio allows one customer per reference.
                            Reference = customer.Reference,
                        },
                    },
                },
                SendOnce,
                cancellationToken);
            return ToCustomer(response, operation, isWrite: true);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw ex.Error.Match(
                onCustomerErrorResponseModel: body => Rejected(ex, operation, CustomerErrorMessages(body)),
                otherwise: _ => Translate(ex, operation, isWrite: true));
        }
        catch (SdkException ex)
        {
            throw Translate(ex, operation, isWrite: true);
        }
    }

    public async Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "find subscription by reference";
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return ToSubscription(response, operation, isWrite: false);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            var notFound = ex.Error.Match(onNoContent: _ => true, otherwise: _ => false);
            if (notFound)
            {
                return null;
            }

            throw Translate(ex, operation, isWrite: false);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, operation, isWrite: false);
        }
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(NewBillingSubscription subscription, CancellationToken cancellationToken)
    {
        const string operation = "create subscription";
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new Sdk.CreateSubscriptionRequest
                    {
                        Subscription = new Sdk.CreateSubscription
                        {
                            ProductHandle = subscription.PlanHandle,
                            // By reference, not by numeric id: references survive a site re-seed.
                            CustomerReference = subscription.CustomerReference,
                            // The application's own key for this subscription — what FindSubscription
                            // searches by when the outcome of this call has to be settled.
                            Reference = subscription.Reference,
                            // "remittance" = billed by invoice. Left unset, Maxio collects automatically
                            // and refuses the signup when no payment method is on file for the first charge.
                            PaymentCollectionMethod = subscription.CollectByInvoice ? Sdk.Enums.CollectionMethod.Remittance : null,
                        },
                    },
                },
                SendOnce,
                cancellationToken);
            return ToSubscription(response, operation, isWrite: true);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onErrorListResponseModel: body => Rejected(ex, operation, CleanMessages(body.Errors)),
                otherwise: _ => Translate(ex, operation, isWrite: true));
        }
        catch (SdkException ex)
        {
            // Includes a 422 whose body does not fit the generated error model: it arrives as
            // ResponseDeserializationException and keeps its status, so it is still a rejection.
            throw Translate(ex, operation, isWrite: true);
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>?> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        const string operation = "list customer subscriptions";
        try
        {
            var items = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken) ?? Array.Empty<Sdk.SubscriptionResponse>();

            return items
                .Select(item => item?.Subscription)
                .Where(subscription => subscription?.Id is not null)
                .Select(subscription => MapSubscription(subscription!, subscription!.Id!.Value))
                .ToList();
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // the provider no longer knows this customer id
        }
        catch (SdkException ex)
        {
            throw Translate(ex, operation, isWrite: false);
        }
    }

    // ---- mapping -----------------------------------------------------------------------------------

    private static SubscriptionPlan ToPlan(Sdk.Product product) =>
        new(
            Handle: product.Handle!,
            Name: string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name!,
            Description: product.Description,
            PriceInCents: product.PriceInCents,
            Interval: product.Interval,
            IntervalUnit: product.IntervalUnit?.Value,
            RequiresPaymentMethod: product.RequireCreditCard ?? false);

    private BillingCustomer ToCustomer(Sdk.CustomerResponse? response, string operation, bool isWrite)
    {
        if (response?.Customer?.Id is not int id)
        {
            throw Unreadable(operation, isWrite);
        }

        return new BillingCustomer(id, response.Customer.Reference);
    }

    private BillingSubscription ToSubscription(Sdk.SubscriptionResponse? response, string operation, bool isWrite)
    {
        // Every member of the envelope is optional in the SDK model. A success reply without a subscription
        // id cannot be used — and is not evidence that the subscription does not exist.
        if (response?.Subscription?.Id is not int id)
        {
            throw Unreadable(operation, isWrite);
        }

        return MapSubscription(response.Subscription, id);
    }

    private static BillingSubscription MapSubscription(Sdk.Subscription subscription, int id) =>
        new(
            Id: id,
            Reference: subscription.Reference,
            // An open enum: a state this SDK version does not declare still carries its wire value.
            State: subscription.State?.Value ?? "unknown",
            PlanHandle: subscription.Product?.Handle,
            PlanName: subscription.Product?.Name,
            PriceInCents: subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            Currency: subscription.Currency,
            PaymentCollectionMethod: subscription.PaymentCollectionMethod?.Value,
            Interval: subscription.Product?.Interval,
            IntervalUnit: subscription.Product?.IntervalUnit?.Value,
            // "next_assessment_at ... will usually track the current_period_ends_at"; null = not scheduled yet.
            NextBillingAt: (subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt)?.ToUniversalTime(),
            CurrentPeriodEndsAt: subscription.CurrentPeriodEndsAt?.ToUniversalTime(),
            ActivatedAt: subscription.ActivatedAt?.ToUniversalTime(),
            CreatedAt: subscription.CreatedAt?.ToUniversalTime());

    private static IReadOnlyList<string> CustomerErrorMessages(Sdk.CustomerErrorResponseModel body) =>
        body.Errors is null
            ? Array.Empty<string>()
            : body.Errors.Match(
                onCustomerError: error => CleanMessages(new[] { error.Customer }),
                onListOfString: CleanMessages,
                otherwise: _ => Array.Empty<string>());

    private static IReadOnlyList<string> CleanMessages(IEnumerable<string?>? messages) =>
        messages is null
            ? Array.Empty<string>()
            : messages.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m!.Trim()).ToList();

    // ---- the one failure ladder ---------------------------------------------------------------------

    private BillingProviderException Rejected(ApiException exception, string operation, IReadOnlyList<string> details)
    {
        _logger.LogWarning(
            "Maxio rejected '{Operation}' with HTTP {StatusCode}: {Errors}",
            operation, (int)exception.StatusCode, string.Join(" | ", details));
        return new BillingProviderException(
            BillingFailureKind.Rejected,
            "The billing provider rejected the request.",
            (int)exception.StatusCode,
            details,
            innerException: exception);
    }

    private BillingProviderException ProductFamilyNotFound(ApiException exception)
    {
        _logger.LogError(
            exception,
            "Maxio does not know the product family configured in {Section}:{Key} (HTTP {StatusCode}).",
            MaxioSettings.SectionName, nameof(MaxioSettings.ProductFamilyHandle), (int)exception.StatusCode);
        return new BillingProviderException(
            BillingFailureKind.Misconfigured,
            "Subscription billing is not available right now.",
            (int)exception.StatusCode,
            innerException: exception);
    }

    private BillingProviderException Unreadable(string operation, bool isWrite)
    {
        _logger.LogError("Maxio answered '{Operation}' successfully but without the expected record.", operation);
        return new BillingProviderException(
            BillingFailureKind.UnreadableResponse,
            "The billing provider returned a response that could not be processed.",
            outcomeUnknown: isWrite);
    }

    private BillingProviderException Translate(
        SdkException exception, string operation, bool isWrite, bool notFoundIsMisconfiguration = false)
    {
        switch (exception)
        {
            case ResponseDeserializationException unreadable when (int)unreadable.StatusCode is >= 200 and < 300:
                // The call succeeded at the provider and the reply could not be read: on a write the
                // outcome is unknown, not failed.
                _logger.LogError(exception, "Maxio '{Operation}' returned an unreadable success response.", operation);
                return new BillingProviderException(
                    BillingFailureKind.UnreadableResponse,
                    "The billing provider returned a response that could not be processed.",
                    (int)unreadable.StatusCode,
                    outcomeUnknown: isWrite,
                    innerException: exception);

            case ApiException answered:
                // An error status — typed, raw, or with a body that did not fit its model (the detail is
                // lost but the status, and therefore the kind of failure, is not).
                return FromStatus(answered, operation, isWrite, notFoundIsMisconfiguration);

            case SdkTimeoutException:
                _logger.LogError(exception, "Maxio '{Operation}' timed out.", operation);
                return new BillingProviderException(
                    BillingFailureKind.Timeout,
                    "The billing provider did not answer in time.",
                    outcomeUnknown: isWrite,
                    innerException: exception);

            case SdkConnectionException:
                _logger.LogError(exception, "Maxio '{Operation}' failed: no usable response.", operation);
                return new BillingProviderException(
                    BillingFailureKind.Unavailable,
                    "The billing provider could not be reached.",
                    outcomeUnknown: isWrite,
                    innerException: exception);

            case AuthSchemeException:
                _logger.LogError(exception, "Maxio '{Operation}' was not sent: the store's Maxio credentials are not usable.", operation);
                return new BillingProviderException(
                    BillingFailureKind.Misconfigured,
                    "Subscription billing is not available right now.",
                    innerException: exception);

            default:
                _logger.LogError(exception, "Maxio '{Operation}' failed.", operation);
                return new BillingProviderException(
                    BillingFailureKind.Unavailable,
                    "The billing provider could not be reached.",
                    outcomeUnknown: isWrite,
                    innerException: exception);
        }
    }

    private BillingProviderException FromStatus(
        ApiException exception, string operation, bool isWrite, bool notFoundIsMisconfiguration)
    {
        var status = (int)exception.StatusCode;
        switch (status)
        {
            case 401 or 403:
                // OUR credentials — the shopper did nothing wrong and cannot fix it.
                _logger.LogError(exception, "Maxio refused the store's credentials on '{Operation}' (HTTP {StatusCode}).", operation, status);
                return new BillingProviderException(
                    BillingFailureKind.Misconfigured, "Subscription billing is not available right now.", status, innerException: exception);

            case 404 when notFoundIsMisconfiguration:
                return ProductFamilyNotFound(exception);

            case 429:
                // OUR quota.
                _logger.LogError(exception, "Maxio rate-limited '{Operation}'.", operation);
                return new BillingProviderException(
                    BillingFailureKind.RateLimited, "Subscription billing is busy right now. Please try again shortly.", status, innerException: exception);

            case 408:
                _logger.LogError(exception, "Maxio timed out on '{Operation}' (HTTP 408).", operation);
                return new BillingProviderException(
                    BillingFailureKind.Timeout, "The billing provider did not answer in time.", status, innerException: exception);

            case >= 400 and < 500:
                _logger.LogWarning(exception, "Maxio rejected '{Operation}' with HTTP {StatusCode}.", operation, status);
                return new BillingProviderException(
                    BillingFailureKind.Rejected, "The billing provider rejected the request.", status, innerException: exception);

            default:
                // 5xx (or anything unexpected): on a write the provider may have acted before failing.
                _logger.LogError(exception, "Maxio '{Operation}' failed with HTTP {StatusCode}.", operation, status);
                return new BillingProviderException(
                    BillingFailureKind.Unavailable, "The billing provider is not available right now.", status,
                    outcomeUnknown: isWrite, innerException: exception);
        }
    }
}
