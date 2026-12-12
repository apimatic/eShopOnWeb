using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The only class that talks to the Maxio Advanced Billing SDK. It translates every SDK failure into
/// <see cref="BillingException"/> through one ladder, and maps SDK models onto this application's own
/// types so nothing outside this file depends on the SDK's shapes.
/// </summary>
public class MaxioBillingGateway
{
    /// <summary>The largest page <c>ListProductsForProductFamily</c> accepts.</summary>
    internal const int PlanPageSize = 200;

    /// <summary>Backstop for the plan walk; hitting it marks the catalog as truncated.</summary>
    internal const int MaxPlanPages = 5;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- reads

    /// <summary>Walks the configured family's products page by page, bounded by <see cref="MaxPlanPages"/>.</summary>
    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        const string operation = "ProductFamilies.ListProductsForProductFamily";
        var plans = new List<BillingPlan>();

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        // Handles are stable across re-seeds; numeric ids are not.
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlanPageSize,
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: _ => Fail(operation, ex, new BillingException(BillingFailureKind.Misconfigured,
                        "The configured subscription catalog was not found at the billing provider.", ex.StatusCode, innerException: ex)),
                    otherwise: _ => Translate(operation, ex, isWrite: false));
            }
            catch (SdkException ex)
            {
                throw Translate(operation, ex, isWrite: false);
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                throw TimedOut(operation, ex, isWrite: false);
            }

            foreach (var product in items.Select(i => i.Product))
            {
                if (string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(new BillingPlan(
                    product.Id,
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value,
                    product.RequireCreditCard == true));
            }

            if (items.Count < PlanPageSize)
            {
                return new PlanCatalog(plans, Truncated: false);
            }
        }

        _logger.LogWarning("Plan catalog walk stopped at the {MaxPages}-page cap; the plan list is truncated.", MaxPlanPages);
        return new PlanCatalog(plans, Truncated: true);
    }

    /// <summary>Returns the Maxio customer id for <paramref name="reference"/>, or <c>null</c> when none exists.</summary>
    public async Task<int?> FindCustomerIdByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "Customers.ReadCustomerByReference";
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer.Id
                ?? throw Fail(operation, null, new BillingException(BillingFailureKind.Unavailable,
                    "The billing provider returned a customer without an id."));
        }
        // Only a 404 means "no such customer". Any other failure must never be read as absence,
        // or the caller would go on to create a duplicate customer.
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw TimedOut(operation, ex, isWrite: false);
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        const string operation = "Customers.ListCustomerSubscriptions";
        try
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);
            return response
                .Select(r => r.Subscription)
                .Where(s => s?.Id is not null)
                .Select(s => Map(s!))
                .ToList();
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw TimedOut(operation, ex, isWrite: false);
        }
    }

    /// <summary>Looks a subscription up by the reference this application sent; <c>null</c> when not found.</summary>
    public async Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "Subscriptions.FindSubscription";
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription?.Id is null ? null : Map(response.Subscription);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.Error.TryGetNoContent(out _))
            {
                return null;
            }
            throw Translate(operation, ex, isWrite: false);
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw TimedOut(operation, ex, isWrite: false);
        }
    }

    /// <summary>Reads one subscription by id; <c>null</c> when Maxio no longer has it.</summary>
    public async Task<BillingSubscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        const string operation = "Subscriptions.ReadSubscription";
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken);
            return response.Subscription?.Id is null ? null : Map(response.Subscription);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw TimedOut(operation, ex, isWrite: false);
        }
    }

    /// <summary>
    /// Reads whether the site runs Relationship Invoicing (the current architecture) or the legacy
    /// Statements architecture; they accept different payment collection methods.
    /// </summary>
    public async Task<SiteBillingArchitecture> ReadSiteArchitectureAsync(CancellationToken cancellationToken)
    {
        const string operation = "Sites.ReadSite";
        try
        {
            var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
            // Relationship Invoicing is the current architecture; treat an absent flag as that.
            return response.Site.RelationshipInvoicingEnabled == false
                ? SiteBillingArchitecture.Statements
                : SiteBillingArchitecture.RelationshipInvoicing;
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw TimedOut(operation, ex, isWrite: false);
        }
    }

    // ---------------------------------------------------------------- writes

    /// <summary>
    /// Creates the Maxio customer for <paramref name="reference"/>. Maxio allows one customer per
    /// reference, so a repeat is refused (422) rather than duplicated. Throws
    /// <see cref="BillingFailureKind.OutcomeUnknown"/> when the create may have landed.
    /// </summary>
    public async Task<int> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken cancellationToken)
    {
        const string operation = "Customers.CreateCustomer";
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = email,
                            Reference = reference,
                        },
                    },
                },
                cancellationToken: cancellationToken);
            return response.Customer.Id
                ?? throw Fail(operation, null, new BillingException(BillingFailureKind.OutcomeUnknown,
                    "The billing provider did not return the new customer's id."));
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw ex.Error.Match(
                onCustomerErrorResponse1: body => Fail(operation, ex, new BillingException(BillingFailureKind.Rejected,
                    "The billing provider rejected the customer details.", ex.StatusCode, CustomerErrors(body), ex)),
                otherwise: _ => Translate(operation, ex, isWrite: true));
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: true);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw TimedOut(operation, ex, isWrite: true);
        }
    }

    /// <summary>
    /// Enrolls <paramref name="customerId"/> in <paramref name="productHandle"/> on invoice-based
    /// (non-automatic) collection, tagging the subscription
    /// with <paramref name="reference"/> so an ambiguous outcome can be settled with
    /// <see cref="FindSubscriptionByReferenceAsync"/>. The SDK never resends this POST on a timeout,
    /// connection failure or 5xx (POST is not in its idempotent-method list); those surface as
    /// <see cref="BillingFailureKind.OutcomeUnknown"/>.
    /// </summary>
    public async Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference,
        SiteBillingArchitecture architecture, CancellationToken cancellationToken)
    {
        const string operation = "Subscriptions.CreateSubscription";
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = productHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            // The storefront collects no card, so the signup balance must not be charged
                            // automatically: Maxio invoices it instead. Remittance on Relationship
                            // Invoicing sites, invoice on legacy Statements sites.
                            PaymentCollectionMethod = architecture == SiteBillingArchitecture.Statements
                                ? CollectionMethod.Invoice
                                : CollectionMethod.Remittance,
                        },
                    },
                },
                cancellationToken: cancellationToken);

            if (response.Subscription?.Id is null)
            {
                throw Fail(operation, null, new BillingException(BillingFailureKind.OutcomeUnknown,
                    "The billing provider answered without the created subscription."));
            }
            return Map(response.Subscription);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onErrorListResponse1: body => Fail(operation, ex, new BillingException(BillingFailureKind.Rejected,
                    "The billing provider rejected the subscription.", ex.StatusCode, body.Errors.ToList(), ex)),
                otherwise: _ => Translate(operation, ex, isWrite: true));
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: true);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw TimedOut(operation, ex, isWrite: true);
        }
    }

    // ---------------------------------------------------------------- mapping

    internal static readonly SubscriptionState[] EndedStates =
    [
        SubscriptionState.Canceled,
        SubscriptionState.Expired,
        SubscriptionState.FailedToCreate,
    ];

    private static BillingSubscription Map(Subscription s)
    {
        var state = s.State?.Value ?? "unknown";
        // Any state Maxio adds later counts as live, so the duplicate guard errs on the safe side.
        var isLive = s.State is null || !EndedStates.Contains(s.State);
        return new BillingSubscription(
            s.Id!.Value,
            s.Reference,
            s.Customer?.Id,
            s.Product?.Handle,
            s.Product?.Name,
            state,
            isLive,
            s.ProductPriceInCents,
            s.Currency,
            s.NextAssessmentAt,
            s.CurrentPeriodEndsAt,
            s.CreatedAt);
    }

    private static IReadOnlyList<string> CustomerErrors(CustomerErrorResponse1 body) =>
        body.Errors is null
            ? Array.Empty<string>()
            : body.Errors.Match(
                onCustomerError: e => e.Customer is null ? Array.Empty<string>() : new[] { e.Customer },
                onListOfString: list => list.ToArray(),
                otherwise: (JsonElement _) => Array.Empty<string>());

    // ---------------------------------------------------------------- the one error ladder

    /// <summary>
    /// Maps every SDK failure the same way for every operation. For a write, any failure where the
    /// provider may already have acted becomes <see cref="BillingFailureKind.OutcomeUnknown"/>.
    /// </summary>
    private BillingException Translate(string operation, SdkException ex, bool isWrite)
    {
        BillingException result = ex switch
        {
            AuthSchemeException => new(BillingFailureKind.Misconfigured,
                "Billing provider credentials are not configured.", innerException: ex),

            ResponseDeserializationException rde when isWrite && (int)rde.StatusCode is >= 200 and < 300 => new(
                BillingFailureKind.OutcomeUnknown, "The billing provider's response could not be read.", rde.StatusCode, innerException: ex),
            ResponseDeserializationException rde when (int)rde.StatusCode is >= 200 and < 300 => new(
                BillingFailureKind.Unavailable, "The billing provider returned a response that could not be processed.", rde.StatusCode, innerException: ex),

            ApiException api => FromStatus(api.StatusCode, isWrite, ex),

            SdkTimeoutException when isWrite => new(BillingFailureKind.OutcomeUnknown,
                "The billing provider did not answer in time.", innerException: ex),
            SdkTimeoutException => new(BillingFailureKind.Unavailable,
                "The billing provider did not answer in time.", innerException: ex),

            SdkConnectionException when isWrite => new(BillingFailureKind.OutcomeUnknown,
                "The connection to the billing provider failed.", innerException: ex),
            _ => new(BillingFailureKind.Unavailable,
                "The billing provider could not be reached.", innerException: ex),
        };

        return Fail(operation, ex, result);
    }

    private static BillingException FromStatus(HttpStatusCode status, bool isWrite, Exception ex)
    {
        var code = (int)status;
        return code switch
        {
            // Our credentials, not the caller's.
            401 or 403 => new(BillingFailureKind.Misconfigured, "The billing provider rejected this application's credentials.", status, innerException: ex),
            // Our quota; the provider says it did not process the request.
            429 => new(BillingFailureKind.Unavailable, "The billing provider is rate limiting requests; try again shortly.", status, innerException: ex),
            >= 400 and < 500 when isWrite => new(BillingFailureKind.Rejected, "The billing provider rejected the request.", status, innerException: ex),
            // A read we built was refused: our configuration or data, not something the caller can fix.
            >= 400 and < 500 => new(BillingFailureKind.Misconfigured, "The billing provider rejected a lookup.", status, innerException: ex),
            // A 5xx on a write may still have been processed.
            _ when isWrite => new(BillingFailureKind.OutcomeUnknown, "The billing provider failed while processing the request.", status, innerException: ex),
            _ => new(BillingFailureKind.Unavailable, "The billing provider is unavailable.", status, innerException: ex),
        };
    }

    private BillingException TimedOut(string operation, OperationCanceledException ex, bool isWrite) =>
        Fail(operation, ex, new BillingException(
            isWrite ? BillingFailureKind.OutcomeUnknown : BillingFailureKind.Unavailable,
            "The billing provider did not answer within the time budget.", innerException: ex));

    /// <summary>Logs the failure once, with the call's identity and never a body or query string.</summary>
    private BillingException Fail(string operation, Exception? ex, BillingException result)
    {
        var sdk = ex as SdkException;
        var level = result.Kind is BillingFailureKind.Rejected ? LogLevel.Warning : LogLevel.Error;
        var providerBody = ex is ApiException<RawError> raw && raw.StatusCode == HttpStatusCode.TooManyRequests
            ? Truncate(raw.Error.ReadAsString(), 300) // carries Maxio's support-tracking reference
            : null;

        _logger.Log(level, ex,
            "Maxio {Operation} failed: {FailureKind} (provider status {ProviderStatus}) {Method} {Path} {Details} {ProviderBody}",
            operation, result.Kind, (int?)result.ProviderStatus, sdk?.Method?.Method, sdk?.RequestUri?.GetLeftPart(UriPartial.Path),
            string.Join("; ", result.Details), providerBody);
        return result;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
