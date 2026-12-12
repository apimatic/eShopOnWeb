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
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SdkModels = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Fronts the Maxio Advanced Billing SDK client. Each method maps one SDK operation and translates
/// every SDK failure into a caller-safe <see cref="BillingException"/>.
/// </summary>
public sealed class MaxioBillingGateway : IBillingGateway
{
    /// <summary>Products requested per page (Maxio caps <c>per_page</c> at 200).</summary>
    public const int PlansPerPage = 200;

    /// <summary>Page cap for the plan listing — the bound that does not depend on the provider.</summary>
    public const int MaxPlanPages = 5;

    // Writes are never resent by the SDK: a resent create is a duplicate customer/subscription.
    // Failures are settled by re-reading Maxio instead (see SubscriptionBillingService).
    private static readonly RequestOptions NoResend = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    // The site's invoicing architecture changes only by account reconfiguration; cached for the process lifetime.
    private volatile SdkModels.Enums.CollectionMethod? _invoiceCollectionMethod;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _settings.Value.ProductFamilyHandle!.Trim();
        var plans = new List<BillingPlan>();
        var isPartial = false;

        for (var page = 1; ; page++)
        {
            IReadOnlyList<SdkModels.ProductResponse> batch;
            try
            {
                batch = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + familyHandle,
                        Page = page,
                        PerPage = PlansPerPage,
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: _ =>
                    {
                        _logger.LogError("Maxio has no product family with the configured handle (Maxio:ProductFamilyHandle); HTTP {Status}.", (int)ex.StatusCode);
                        return new BillingException(StatusCodes.Status502BadGateway, "The subscription plan catalog is not available.", ex, (int)ex.StatusCode);
                    },
                    otherwise: _ => Translate(ex, "ListProductsForProductFamily"));
            }
            catch (SdkException ex)
            {
                throw Translate(ex, "ListProductsForProductFamily");
            }

            foreach (var item in batch)
            {
                var product = item?.Product;
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(new BillingPlan(
                    product.Handle,
                    string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
                    product.Description,
                    product.PriceInCents ?? 0,
                    product.Interval,
                    product.IntervalUnit?.Value,
                    product.RequireCreditCard));
            }

            if (batch.Count < PlansPerPage)
            {
                break;
            }

            if (page >= MaxPlanPages)
            {
                isPartial = true;
                _logger.LogWarning("Maxio plan listing stopped at the {MaxPages}-page cap; the plan catalog is marked partial.", MaxPlanPages);
                break;
            }
        }

        return new PlanCatalog(
            plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList(),
            isPartial);
    }

    public async Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken)
    {
        SdkModels.CustomerResponse response;
        try
        {
            response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "ReadCustomerByReference");
        }

        return response.Customer?.Id
            ?? throw Unreadable("ReadCustomerByReference", "customer without an id");
    }

    public async Task<int> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        SdkModels.CustomerResponse response;
        try
        {
            response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new SdkModels.CreateCustomerRequest
                    {
                        Customer = new SdkModels.CreateCustomer
                        {
                            FirstName = customer.FirstName,
                            LastName = customer.LastName,
                            Email = customer.Email,
                            Reference = customer.Reference,
                        },
                    },
                },
                NoResend,
                cancellationToken);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw ex.Error.Match(
                onCustomerErrorResponse1: body => new BillingRejectedException(
                    "The billing provider rejected the customer record.", CustomerErrors(body), ex, (int)ex.StatusCode),
                otherwise: _ => Translate(ex, "CreateCustomer"));
        }
        catch (Exception ex) when (IsUnknownWriteOutcome(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Maxio CreateCustomer outcome is unknown ({ExceptionType}); it will be settled by re-reading the customer reference.", ex.GetType().Name);
            throw new BillingOutcomeUnknownException("The billing provider did not confirm the customer.", ex);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "CreateCustomer");
        }

        if (response.Customer?.Id is not int id)
        {
            // A 2xx without a usable customer: the write may have landed — treat as unknown, settle by re-read.
            throw new BillingOutcomeUnknownException("The billing provider did not confirm the customer.",
                new InvalidOperationException("CreateCustomer returned no customer id."));
        }

        return id;
    }

    public async Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        SdkModels.SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "FindSubscription");
        }

        // A 200 without a subscription is not proof of absence: never let it unlock a second create.
        return Map(response.Subscription) ?? throw Unreadable("FindSubscription", "no subscription in a 200 response");
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference, CancellationToken cancellationToken)
    {
        // This API collects no payment method, so the subscription is invoiced (the customer pays the
        // invoice) instead of auto-charged. The value must suit the site's invoicing architecture
        // (business rule createSubscription.1); read before the write, so a failure here is not ambiguous.
        var collectionMethod = await GetInvoiceCollectionMethodAsync(cancellationToken);

        SdkModels.SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new SdkModels.CreateSubscriptionRequest
                    {
                        Subscription = new SdkModels.CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                NoResend,
                cancellationToken);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onErrorListResponse1: body => new BillingRejectedException(
                    "The billing provider rejected the subscription.", body.Errors.Where(e => !string.IsNullOrWhiteSpace(e)).ToList(), ex, (int)ex.StatusCode),
                otherwise: _ => Translate(ex, "CreateSubscription"));
        }
        catch (Exception ex) when (IsUnknownWriteOutcome(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Maxio CreateSubscription outcome is unknown ({ExceptionType}); it will be settled by re-reading the subscription reference.", ex.GetType().Name);
            throw new BillingOutcomeUnknownException("The billing provider did not confirm the subscription.", ex);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "CreateSubscription");
        }

        return Map(response.Subscription)
            ?? throw new BillingOutcomeUnknownException("The billing provider did not confirm the subscription.",
                new InvalidOperationException("CreateSubscription returned no subscription."));
    }

    public async Task<BillingSubscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        SdkModels.SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "ReadSubscription");
        }

        return Map(response.Subscription) ?? throw Unreadable("ReadSubscription", "no subscription in a 200 response");
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        IReadOnlyList<SdkModels.SubscriptionResponse> response;
        try
        {
            response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "ListCustomerSubscriptions");
        }

        return response
            .Select(r => Map(r?.Subscription))
            .OfType<BillingSubscription>()
            .ToList();
    }

    /// <summary>
    /// The invoice-based collection method valid for the site: <c>remittance</c> on Relationship Invoicing
    /// sites, <c>invoice</c> on legacy statement-based sites. Read once from ReadSite and cached.
    /// </summary>
    private async Task<SdkModels.Enums.CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_invoiceCollectionMethod is { } cached)
        {
            return cached;
        }

        SdkModels.SiteResponse response;
        try
        {
            response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "ReadSite");
        }

        var site = response.Site;
        if (site.Test == false)
        {
            _logger.LogWarning("The configured Maxio site is not a test site: subscriptions created here are live.");
        }

        var method = site.RelationshipInvoicingEnabled switch
        {
            true => SdkModels.Enums.CollectionMethod.Remittance,
            false => SdkModels.Enums.CollectionMethod.Invoice,
            null => throw Unreadable("ReadSite", "relationship_invoicing_enabled is missing, so the invoicing architecture is unknown"),
        };

        _logger.LogInformation("Maxio site invoicing architecture: {Architecture}; subscriptions use payment collection method {Method}.",
            site.RelationshipInvoicingEnabled == true ? "relationship invoicing" : "statements", method.Value);
        _invoiceCollectionMethod = method;
        return method;
    }

    private static BillingSubscription? Map(SdkModels.Subscription? s)
    {
        if (s?.Id is not int id)
        {
            return null;
        }

        return new BillingSubscription(
            id,
            s.Reference,
            s.State?.Value,
            s.Product?.Handle,
            s.Product?.Name,
            s.ProductPriceInCents,
            s.Currency,
            s.CurrentPeriodEndsAt,
            s.NextAssessmentAt,
            s.ActivatedAt,
            s.CreatedAt,
            s.Customer?.Id);
    }

    private static IReadOnlyList<string> CustomerErrors(SdkModels.CustomerErrorResponse1 body)
    {
        var errors = body.Errors;
        if (errors is null)
        {
            return Array.Empty<string>();
        }

        if (errors.TryGetListOfString(out var list))
        {
            return list.Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
        }

        if (errors.TryGetCustomerError(out var customerError) && !string.IsNullOrWhiteSpace(customerError.Customer))
        {
            return new[] { customerError.Customer };
        }

        // An error shape this SDK version does not model: keep the rejection, drop the unknown detail.
        return Array.Empty<string>();
    }

    /// <summary>
    /// True when a write may have reached Maxio without us learning the result: transport failure or
    /// timeout after send, an unreadable 2xx body, or our own budget/caller cancellation mid-flight.
    /// </summary>
    private static bool IsUnknownWriteOutcome(Exception ex, CancellationToken cancellationToken) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        ResponseDeserializationException rde => (int)rde.StatusCode is >= 200 and < 300,
        OperationCanceledException => cancellationToken.IsCancellationRequested,
        _ => false,
    };

    private BillingException Unreadable(string operation, string detail)
    {
        _logger.LogError("Maxio {Operation} returned an unusable response: {Detail}.", operation, detail);
        return new BillingException(StatusCodes.Status502BadGateway,
            "The billing provider returned a response that could not be processed.");
    }

    /// <summary>The single mapping from SDK failure kind to the status our caller sees.</summary>
    private BillingException Translate(Exception ex, string operation)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio {Operation} returned a body that did not match {TargetType} (HTTP {Status}).",
                    operation, rde.TargetType.Name, (int)rde.StatusCode);
                return new BillingException(StatusCodes.Status502BadGateway,
                    "The billing provider returned a response that could not be processed.", rde, (int)rde.StatusCode);

            case ApiException api when api.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                // Our credentials, not the caller's fault.
                _logger.LogError("Maxio {Operation} refused our credentials (HTTP {Status}); check Maxio:ApiKey / Maxio:Subdomain.",
                    operation, (int)api.StatusCode);
                return new BillingException(StatusCodes.Status502BadGateway, "The billing provider is unavailable.", api, (int)api.StatusCode);

            case ApiException api when (int)api.StatusCode == StatusCodes.Status429TooManyRequests:
                _logger.LogWarning("Maxio {Operation} rate-limited the request (HTTP 429).", operation);
                return new BillingException(StatusCodes.Status503ServiceUnavailable, "The billing provider is busy. Try again shortly.", api, 429);

            case ApiException api:
                _logger.LogError("Maxio {Operation} failed with HTTP {Status}.", operation, (int)api.StatusCode);
                return new BillingException(StatusCodes.Status502BadGateway, "The billing provider could not complete the request.", api, (int)api.StatusCode);

            case SdkTimeoutException timeout:
                _logger.LogWarning("Maxio {Operation} did not answer within {Timeout}.", operation, timeout.Timeout);
                return new BillingException(StatusCodes.Status504GatewayTimeout, "The billing provider did not answer in time.", timeout);

            case SdkConnectionException connection:
                _logger.LogWarning(connection, "Maxio {Operation} could not be reached.", operation);
                return new BillingException(StatusCodes.Status503ServiceUnavailable, "The billing provider is unreachable. Try again shortly.", connection);

            case AuthSchemeException auth:
                _logger.LogError(auth, "Maxio {Operation} could not be authenticated; the Maxio credentials are not configured.", operation);
                return new BillingException(StatusCodes.Status502BadGateway, "The billing provider is not configured.", auth);

            default:
                _logger.LogError(ex, "Maxio {Operation} failed unexpectedly.", operation);
                return new BillingException(StatusCodes.Status502BadGateway, "The billing provider could not complete the request.", ex);
        }
    }
}
