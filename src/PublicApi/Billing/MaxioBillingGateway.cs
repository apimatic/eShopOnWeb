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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SdkModels = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The only class that talks to the Maxio Advanced Billing SDK. It translates SDK models into the
/// app's billing records and the SDK exception family into <see cref="BillingProviderException"/>.
/// </summary>
public sealed class MaxioBillingGateway : IBillingGateway
{
    // Product list page size: the request record documents a maximum of 200.
    private const int ProductsPerPage = 200;

    // Writes are sent at most once: the SDK never resends a POST on 5xx/transport failures, and this
    // also stops the 408/425/429/503 resend. Ambiguous outcomes are settled by re-reading by reference.
    private static readonly RequestOptions SendAtMostOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<BillingPlan>();
        var familyId = "handle:" + _settings.ProductFamilyHandle!.Trim();
        var complete = false;

        for (var page = 1; page <= _settings.MaxPlanPages; page++)
        {
            IReadOnlyList<SdkModels.ProductResponse> products;
            try
            {
                products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = page,
                        PerPage = ProductsPerPage,
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: _ => Log(new BillingProviderException(
                        BillingFailureKind.Misconfigured,
                        "The configured billing product family was not found.",
                        ex.StatusCode, innerException: ex), "ListProductsForProductFamily"),
                    otherwise: _ => Translate(ex, isWrite: false, "ListProductsForProductFamily"));
            }
            catch (ResponseDeserializationException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // A 404 whose body is not the declared one: still "the configured family does not exist".
                throw Log(new BillingProviderException(
                    BillingFailureKind.Misconfigured,
                    "The configured billing product family was not found.",
                    ex.StatusCode, innerException: ex), "ListProductsForProductFamily");
            }
            catch (SdkException ex)
            {
                throw Translate(ex, isWrite: false, "ListProductsForProductFamily");
            }

            foreach (var item in products)
            {
                var plan = ToPlan(item?.Product);
                if (plan is not null)
                {
                    plans.Add(plan);
                }
            }

            // A short (or empty) page is the end of the list.
            if (products.Count < ProductsPerPage)
            {
                complete = true;
                break;
            }
        }

        if (!complete)
        {
            _logger.LogWarning(
                "Maxio product list for family {ProductFamilyHandle} hit the page cap ({MaxPages} pages); the plan list is incomplete.",
                _settings.ProductFamilyHandle, _settings.MaxPlanPages);
        }

        return new PlanCatalog(plans, complete);
    }

    public async Task<int?> FindCustomerIdByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);

            return response.Customer?.Id
                ?? throw Log(new BillingProviderException(
                    BillingFailureKind.InvalidResponse,
                    "The billing provider returned a customer without an id.",
                    HttpStatusCode.OK), "ReadCustomerByReference");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Not-found is not a declared body for this operation; a 404 status means "no customer has this reference".
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, isWrite: false, "ReadCustomerByReference");
        }
    }

    public async Task<int> CreateCustomerAsync(BillingUser user, string firstName, string lastName, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new SdkModels.CreateCustomerRequest
                    {
                        Customer = new SdkModels.CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = user.Email,
                            Reference = user.Reference,
                        },
                    },
                },
                SendAtMostOnce,
                cancellationToken);

            return response.Customer?.Id
                ?? throw Log(new BillingProviderException(
                    BillingFailureKind.OutcomeUnknown,
                    "The billing provider did not return the created customer.",
                    HttpStatusCode.OK), "CreateCustomer");
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw ex.Error.Match(
                onCustomerErrorResponse1: body => Log(new BillingProviderException(
                    BillingFailureKind.Rejected,
                    "The billing provider rejected the customer.",
                    ex.StatusCode,
                    CustomerErrorMessages(body)), "CreateCustomer"),
                otherwise: _ => Translate(ex, isWrite: true, "CreateCustomer"));
        }
        catch (SdkException ex)
        {
            throw Translate(ex, isWrite: true, "CreateCustomer");
        }
    }

    public async Task<BillingCollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken cancellationToken)
    {
        bool? relationshipInvoicing;
        try
        {
            var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
            relationshipInvoicing = response.Site.RelationshipInvoicingEnabled;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, isWrite: false, "ReadSite");
        }

        // A missing flag is "unknown", not "false" (rule every-request.14): never guess the architecture.
        return relationshipInvoicing switch
        {
            true => BillingCollectionMethod.Remittance,
            false => BillingCollectionMethod.Invoice,
            null => throw Log(new BillingProviderException(
                BillingFailureKind.Misconfigured,
                "The billing site's invoicing architecture could not be determined.",
                HttpStatusCode.OK), "ReadSite"),
        };
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string subscriptionReference,
        BillingCollectionMethod collectionMethod, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new SdkModels.CreateSubscriptionRequest
                    {
                        Subscription = new SdkModels.CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = subscriptionReference,
                            // No payment method is captured in this flow, so the subscription is billed by
                            // invoice instead of an automatic charge (rules createSubscription.1/.6/.19).
                            PaymentCollectionMethod = collectionMethod == BillingCollectionMethod.Remittance
                                ? CollectionMethod.Remittance
                                : CollectionMethod.Invoice,
                        },
                    },
                },
                SendAtMostOnce,
                cancellationToken);

            return ToSubscription(response.Subscription)
                ?? throw Log(new BillingProviderException(
                    BillingFailureKind.OutcomeUnknown,
                    "The billing provider did not return the created subscription.",
                    HttpStatusCode.OK), "CreateSubscription");
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onErrorListResponse1: body => Log(new BillingProviderException(
                    BillingFailureKind.Rejected,
                    "The billing provider rejected the subscription.",
                    ex.StatusCode,
                    body.Errors.Where(e => !string.IsNullOrWhiteSpace(e)).ToList()), "CreateSubscription"),
                otherwise: _ => Translate(ex, isWrite: true, "CreateSubscription"));
        }
        catch (SdkException ex)
        {
            throw Translate(ex, isWrite: true, "CreateSubscription");
        }
    }

    public async Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string subscriptionReference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = subscriptionReference },
                cancellationToken: cancellationToken);

            return ToSubscription(response.Subscription);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.Error.TryGetNoContent(out _))
            {
                return null; // 404: no subscription carries this reference
            }

            throw Translate(ex, isWrite: false, "FindSubscription");
        }
        catch (SdkException ex)
        {
            throw Translate(ex, isWrite: false, "FindSubscription");
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);

            return response
                .Select(r => ToSubscription(r?.Subscription))
                .Where(s => s is not null)
                .Select(s => s!)
                .ToList();
        }
        catch (SdkException ex)
        {
            throw Translate(ex, isWrite: false, "ListCustomerSubscriptions");
        }
    }

    private static BillingPlan? ToPlan(SdkModels.Product? product)
    {
        if (product is null
            || string.IsNullOrWhiteSpace(product.Handle)
            || product.PriceInCents is null
            || product.ArchivedAt is not null
            // No card capture in this flow: a product that requires a card cannot be subscribed to here.
            || product.RequireCreditCard == true)
        {
            return null;
        }

        return new BillingPlan(
            product.Id,
            product.Handle,
            string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
            product.Description,
            product.PriceInCents.Value,
            product.Interval,
            product.IntervalUnit?.Value);
    }

    private static BillingSubscription? ToSubscription(SdkModels.Subscription? subscription)
    {
        if (subscription?.Id is not int id)
        {
            return null;
        }

        var state = subscription.State;
        var isTerminal = state is not null
            && (state == SubscriptionState.Canceled
                || state == SubscriptionState.Expired
                || state == SubscriptionState.FailedToCreate);

        return new BillingSubscription(
            id,
            subscription.Reference,
            state?.Value,
            isTerminal,
            subscription.Customer?.Id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.PaymentCollectionMethod?.Value,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            subscription.CurrentPeriodStartedAt,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.CreatedAt);
    }

    private static IReadOnlyList<string> CustomerErrorMessages(SdkModels.CustomerErrorResponse1 body)
    {
        if (body.Errors is null)
        {
            return Array.Empty<string>();
        }

        return body.Errors.Match<IReadOnlyList<string>>(
            onCustomerError: e => string.IsNullOrWhiteSpace(e.Customer) ? Array.Empty<string>() : new[] { e.Customer },
            onListOfString: list => list.Where(m => !string.IsNullOrWhiteSpace(m)).ToList(),
            otherwise: raw => new[] { raw.ToString() });
    }

    /// <summary>
    /// Shared translation for everything that is not an operation's typed error body.
    /// On a write, "no usable answer" means the provider may still have acted: <see cref="BillingFailureKind.OutcomeUnknown"/>.
    /// </summary>
    private BillingProviderException Translate(SdkException ex, bool isWrite, string operation)
    {
        var translated = ex switch
        {
            ResponseDeserializationException rde when (int)rde.StatusCode is >= 200 and < 300 => new BillingProviderException(
                isWrite ? BillingFailureKind.OutcomeUnknown : BillingFailureKind.InvalidResponse,
                "The billing provider returned a response that could not be processed.",
                rde.StatusCode, innerException: ex),
            ApiException api => FromStatus(api.StatusCode, isWrite, ex),
            SdkTimeoutException => new BillingProviderException(
                isWrite ? BillingFailureKind.OutcomeUnknown : BillingFailureKind.Unavailable,
                "The billing provider did not answer in time.", innerException: ex),
            SdkConnectionException => new BillingProviderException(
                isWrite ? BillingFailureKind.OutcomeUnknown : BillingFailureKind.Unavailable,
                "The billing provider could not be reached.", innerException: ex),
            AuthSchemeException => new BillingProviderException(
                BillingFailureKind.Misconfigured,
                "Billing provider credentials are not configured.", innerException: ex),
            _ => new BillingProviderException(
                BillingFailureKind.Unavailable,
                "The billing provider call failed.", innerException: ex),
        };

        return Log(translated, operation);
    }

    private static BillingProviderException FromStatus(HttpStatusCode status, bool isWrite, Exception inner)
    {
        var code = (int)status;
        return code switch
        {
            401 or 403 => new BillingProviderException(BillingFailureKind.Misconfigured,
                "The billing provider refused our credentials.", status, innerException: inner),
            429 => new BillingProviderException(BillingFailureKind.Unavailable,
                "The billing provider is throttling requests; try again shortly.", status, innerException: inner),
            // Only a write carries input the caller chose; a 4xx on a read is our fault, not theirs.
            >= 400 and < 500 when isWrite => new BillingProviderException(BillingFailureKind.Rejected,
                "The billing provider rejected the request.", status, innerException: inner),
            >= 400 and < 500 => new BillingProviderException(BillingFailureKind.InvalidResponse,
                "The billing provider refused a lookup.", status, innerException: inner),
            >= 500 => new BillingProviderException(
                isWrite ? BillingFailureKind.OutcomeUnknown : BillingFailureKind.Unavailable,
                "The billing provider failed to process the request.", status, innerException: inner),
            _ => new BillingProviderException(BillingFailureKind.InvalidResponse,
                "The billing provider returned an unexpected response.", status, innerException: inner),
        };
    }

    private BillingProviderException Log(BillingProviderException ex, string operation)
    {
        // Never log request bodies (customer PII) or credentials; the SDK's own logger masks query values.
        if (ex.Kind == BillingFailureKind.Rejected)
        {
            _logger.LogWarning(
                "Maxio {Operation} rejected with HTTP {ProviderStatus}: {ProviderMessages}",
                operation, (int?)ex.ProviderStatus, string.Join("; ", ex.ProviderMessages));
        }
        else
        {
            _logger.LogError(ex.InnerException,
                "Maxio {Operation} failed ({FailureKind}, HTTP {ProviderStatus})",
                operation, ex.Kind, (int?)ex.ProviderStatus);
        }

        return ex;
    }
}
