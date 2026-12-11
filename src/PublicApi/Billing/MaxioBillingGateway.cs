using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SdkModels = MaxioAdvancedBilling.Models;
using SdkCustomers = MaxioAdvancedBilling.Requests.Customers;
using SdkProductFamilies = MaxioAdvancedBilling.Requests.ProductFamilies;
using SdkSubscriptions = MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The only place in the application that talks to the Maxio SDK. Every SDK failure is translated here, by one
/// catch ladder per operation, into <see cref="BillingProviderException"/> with a caller-safe message.
/// Writes that may have reached Maxio surface as <see cref="BillingFailureKind.OutcomeUnknown"/> so the caller
/// can reconcile instead of reporting a failure.
/// </summary>
public interface IMaxioBillingGateway
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>Returns the Maxio customer id for <paramref name="reference"/>, or null when Maxio has none.</summary>
    Task<int?> FindCustomerIdByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<int> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken);

    /// <summary>
    /// Reads (and caches) the site settings every subscription create depends on. Call before claiming, so a
    /// failure here never leaves a claim behind.
    /// </summary>
    Task EnsureReadyForSubscriptionsAsync(CancellationToken cancellationToken);

    Task<SubscriptionSnapshot> CreateSubscriptionAsync(int customerId, string planHandle, string reference, CancellationToken cancellationToken);

    /// <summary>Returns the subscription carrying <paramref name="reference"/>, or null when Maxio has none.</summary>
    Task<SubscriptionSnapshot?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionSnapshot>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
}

public class MaxioBillingGateway : IMaxioBillingGateway
{
    /// <summary>Maxio's maximum page size for product listings.</summary>
    internal const int PlanPageSize = 200;

    /// <summary>Hard cap on pages walked for one plan listing, independent of the provider's cooperation.</summary>
    internal const int MaxPlanPages = 5;

    private static readonly TimeSpan SiteCacheTtl = TimeSpan.FromHours(1);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        const string operation = "ListProductsForProductFamily";
        var familyHandle = _settings.ProductFamilyHandle!;
        var plans = new List<SubscriptionPlan>();
        var seenProducts = new HashSet<string>(StringComparer.Ordinal);
        var complete = false;

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<SdkModels.ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new SdkProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + familyHandle,
                        Page = page,
                        PerPage = PlanPageSize,
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: message =>
                    {
                        // 404: the configured family does not exist on this site — a deployment fault, not the caller's.
                        _logger.LogError("Maxio {Operation} returned {Status}: configured product family {FamilyHandle} was not found. {ProviderMessage}",
                            operation, (int)ex.StatusCode, familyHandle, Truncate(message));
                        return new BillingProviderException(BillingFailureKind.Unavailable,
                            "The subscription catalog is not available.", (int)ex.StatusCode, innerException: ex);
                    },
                    otherwise: raw => ReadFailure(operation, ex.StatusCode, raw, ex));
            }
            catch (SdkException ex)
            {
                throw CommonReadFailure(operation, ex);
            }

            if (items.Count == 0)
            {
                complete = true;
                break;
            }

            var newOnPage = 0;
            foreach (var product in items.Select(i => i.Product))
            {
                if (product?.Handle is not { Length: > 0 } handle || !seenProducts.Add(handle))
                {
                    continue;
                }
                newOnPage++;
                if (product.ArchivedAt is not null)
                {
                    continue; // archived products cannot be subscribed to
                }
                plans.Add(new SubscriptionPlan(
                    product.Id,
                    handle,
                    product.Name ?? handle,
                    product.Description,
                    product.PriceInCents ?? 0,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (items.Count < PlanPageSize)
            {
                complete = true;
                break;
            }

            if (newOnPage == 0)
            {
                // No-progress guard: the provider handed back a page we had already seen. Stop, and do not claim
                // the list is exhaustive.
                _logger.LogWarning("Maxio {Operation} returned no new products on page {Page}; stopping.", operation, page);
                break;
            }
        }

        if (!complete)
        {
            _logger.LogWarning("Maxio {Operation} stopped at the {MaxPages}-page cap; the plan list is incomplete.", operation, MaxPlanPages);
        }

        _logger.LogInformation("Maxio {Operation} returned {PlanCount} plans for family {FamilyHandle} (complete: {Complete}).",
            operation, plans.Count, familyHandle, complete);
        return new PlanCatalog(plans, complete);
    }

    public async Task<int?> FindCustomerIdByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "ReadCustomerByReference";
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new SdkCustomers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            var id = response.Customer?.Id;
            if (id is null)
            {
                throw new BillingProviderException(BillingFailureKind.Unavailable,
                    "The billing provider returned an unreadable customer record.");
            }
            return id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // Maxio holds no customer with this reference.
        }
        catch (ApiException<RawError> ex)
        {
            throw ReadFailure(operation, ex.StatusCode, ex.Error, ex);
        }
        catch (SdkException ex)
        {
            throw CommonReadFailure(operation, ex);
        }
    }

    public async Task<int> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        const string operation = "CreateCustomer";
        SdkModels.CustomerResponse response;
        try
        {
            response = await _client.Customers.CreateCustomer(
                new SdkCustomers.CreateCustomerOperationRequest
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
                cancellationToken: cancellationToken);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw ex.Error.Match(
                onCustomerErrorResponse1: body =>
                {
                    var errors = body.Errors?.Match(
                        onCustomerError: e => e.Customer is { Length: > 0 } c ? new[] { c } : Array.Empty<string>(),
                        onListOfString: list => list.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray(),
                        otherwise: _ => Array.Empty<string>()) ?? Array.Empty<string>();
                    return Rejected(operation, ex.StatusCode, errors, ex);
                },
                otherwise: raw => WriteFailure(operation, ex.StatusCode, raw, ex));
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            throw CommonWriteFailure(operation, ex, cancellationToken);
        }

        if (response.Customer?.Id is not int id)
        {
            // A 2xx we cannot read an id from: the customer may well exist. Reconcile by reference.
            throw new BillingProviderException(BillingFailureKind.OutcomeUnknown,
                "The billing provider did not confirm the customer.");
        }

        _logger.LogInformation("Maxio {Operation} created customer {CustomerId} for reference {Reference}.", operation, id, customer.Reference);
        return id;
    }

    public async Task<SubscriptionSnapshot> CreateSubscriptionAsync(int customerId, string planHandle, string reference, CancellationToken cancellationToken)
    {
        const string operation = "CreateSubscription";

        // eShopOnWeb captures no card, so Maxio must not try to charge one: bill by invoice. Which invoice
        // method the site accepts depends on its invoicing architecture (read before the write, never guessed).
        var collectionMethod = await GetInvoiceCollectionMethodAsync(cancellationToken);

        SdkModels.SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.CreateSubscription(
                new SdkSubscriptions.CreateSubscriptionOperationRequest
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
                cancellationToken: cancellationToken);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onErrorListResponse1: body => Rejected(operation, ex.StatusCode, body.Errors, ex),
                otherwise: raw => WriteFailure(operation, ex.StatusCode, raw, ex));
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            throw CommonWriteFailure(operation, ex, cancellationToken);
        }

        if (response.Subscription is not { Id: not null } subscription)
        {
            throw new BillingProviderException(BillingFailureKind.OutcomeUnknown,
                "The billing provider did not confirm the subscription.");
        }

        _logger.LogInformation("Maxio {Operation} created subscription {SubscriptionId} ({Reference}) for customer {CustomerId} on plan {PlanHandle}; state {State}.",
            operation, subscription.Id, reference, customerId, planHandle, subscription.State?.Value);
        return ToSnapshot(subscription);
    }

    public async Task<SubscriptionSnapshot?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "FindSubscription";
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new SdkSubscriptions.FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription is { } subscription ? ToSnapshot(subscription) : null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            var notFound = ex.Error.Match(
                onNoContent: _ => true,
                otherwise: _ => false);
            if (notFound)
            {
                return null;
            }
            ex.Error.TryGetRawError(out var raw);
            throw ReadFailure(operation, ex.StatusCode, raw, ex);
        }
        catch (SdkException ex)
        {
            throw CommonReadFailure(operation, ex);
        }
    }

    public async Task<IReadOnlyList<SubscriptionSnapshot>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        const string operation = "ListCustomerSubscriptions";
        try
        {
            var items = await _client.Customers.ListCustomerSubscriptions(
                new SdkCustomers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);
            return items
                .Select(i => i.Subscription)
                .Where(s => s is not null)
                .Select(s => ToSnapshot(s!))
                .ToList();
        }
        catch (ApiException<RawError> ex)
        {
            throw ReadFailure(operation, ex.StatusCode, ex.Error, ex);
        }
        catch (SdkException ex)
        {
            throw CommonReadFailure(operation, ex);
        }
    }

    /// <summary>
    /// The invoice-based collection method valid for this site: <c>remittance</c> on Relationship Invoicing sites,
    /// <c>invoice</c> on legacy Statements sites (both: the customer is invoiced, not charged automatically).
    /// The site's architecture is read once and cached; it does not change at runtime.
    /// </summary>
    public Task EnsureReadyForSubscriptionsAsync(CancellationToken cancellationToken) =>
        GetInvoiceCollectionMethodAsync(cancellationToken);

    internal async Task<SdkModels.Enums.CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken cancellationToken)
    {
        const string operation = "ReadSite";
        var cacheKey = "maxio:site:collection-method";
        if (_cache.TryGetValue(cacheKey, out SdkModels.Enums.CollectionMethod? cached) && cached is not null)
        {
            return cached;
        }

        SdkModels.SiteResponse site;
        try
        {
            site = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex)
        {
            throw ReadFailure(operation, ex.StatusCode, ex.Error, ex);
        }
        catch (SdkException ex)
        {
            throw CommonReadFailure(operation, ex);
        }

        var method = site.Site.RelationshipInvoicingEnabled switch
        {
            true => SdkModels.Enums.CollectionMethod.Remittance,
            false => SdkModels.Enums.CollectionMethod.Invoice,
            null => throw new BillingProviderException(BillingFailureKind.Unavailable,
                "The billing provider's site configuration could not be read."),
        };
        _logger.LogInformation("Maxio site uses {Architecture}; subscriptions are collected by {CollectionMethod}.",
            method == SdkModels.Enums.CollectionMethod.Remittance ? "Relationship Invoicing" : "Statements", method.Value);
        _cache.Set(cacheKey, method, SiteCacheTtl);
        return method;
    }

    internal static SubscriptionSnapshot ToSnapshot(SdkModels.Subscription subscription) => new(
        subscription.Id,
        subscription.Reference,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.Product?.ProductFamily?.Handle,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        subscription.Currency,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit?.Value,
        subscription.State?.Value,
        // next_assessment_at is when Maxio next bills; current_period_ends_at only diverges from it during
        // payment retries, so it is the fallback.
        subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        subscription.CurrentPeriodEndsAt,
        subscription.CreatedAt);

    // ----- failure translation ---------------------------------------------------------------------------

    private BillingProviderException Rejected(string operation, HttpStatusCode status, IReadOnlyList<string> errors, Exception ex)
    {
        _logger.LogWarning("Maxio {Operation} rejected the request with {Status}: {ProviderErrors}",
            operation, (int)status, string.Join(" | ", errors));
        var message = errors.Count > 0
            ? "The billing provider rejected the request: " + string.Join("; ", errors)
            : "The billing provider rejected the request.";
        return new BillingProviderException(BillingFailureKind.Rejected, message, (int)status, errors, ex);
    }

    /// <summary>An error status on a read. Nothing changed at Maxio, so no reconciliation is needed.</summary>
    private BillingProviderException ReadFailure(string operation, HttpStatusCode status, RawError? raw, Exception ex)
    {
        LogProviderError(operation, status, raw, ex);
        return FromStatus(status, ex, writeMayHaveApplied: false);
    }

    /// <summary>An error status on a write: a 4xx means Maxio did not apply it; a 5xx leaves the outcome unknown.</summary>
    private BillingProviderException WriteFailure(string operation, HttpStatusCode status, RawError? raw, Exception ex)
    {
        LogProviderError(operation, status, raw, ex);
        return FromStatus(status, ex, writeMayHaveApplied: true);
    }

    private BillingProviderException CommonReadFailure(string operation, SdkException ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Maxio {Operation} returned an unreadable body ({Status}, target {TargetType}).",
                    operation, (int)rde.StatusCode, rde.TargetType.Name);
                return (int)rde.StatusCode is >= 200 and < 300
                    ? new BillingProviderException(BillingFailureKind.Unavailable, "The billing provider returned an unreadable response.", (int)rde.StatusCode, innerException: ex)
                    : FromStatus(rde.StatusCode, ex, writeMayHaveApplied: false);
            case ApiException api:
                // A typed error this operation does not declare; treat it by status.
                _logger.LogWarning(ex, "Maxio {Operation} failed with {Status}.", operation, (int)api.StatusCode);
                return FromStatus(api.StatusCode, ex, writeMayHaveApplied: false);
            case SdkTimeoutException timeout:
                _logger.LogError(ex, "Maxio {Operation} did not answer within {Timeout}.", operation, timeout.Timeout);
                return new BillingProviderException(BillingFailureKind.Timeout, "The billing provider did not respond in time.", innerException: ex);
            case AuthSchemeException:
                _logger.LogCritical(ex, "Maxio {Operation} could not be authenticated: credentials are missing.", operation);
                return new BillingProviderException(BillingFailureKind.Unavailable, "The billing provider is not available.", innerException: ex);
            default: // SdkConnectionException
                _logger.LogError(ex, "Maxio {Operation} could not reach the billing provider.", operation);
                return new BillingProviderException(BillingFailureKind.Unavailable, "The billing provider could not be reached.", innerException: ex);
        }
    }

    private BillingProviderException CommonWriteFailure(string operation, Exception ex, CancellationToken cancellationToken)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde when (int)rde.StatusCode is >= 200 and < 300 or >= 500:
                _logger.LogError(ex, "Maxio {Operation} returned an unreadable body ({Status}); outcome unknown.", operation, (int)rde.StatusCode);
                return new BillingProviderException(BillingFailureKind.OutcomeUnknown, "The billing provider's answer could not be read.", (int)rde.StatusCode, innerException: ex);
            case ResponseDeserializationException rde:
                _logger.LogWarning(ex, "Maxio {Operation} refused the request with {Status} and an unreadable body.", operation, (int)rde.StatusCode);
                return FromStatus(rde.StatusCode, ex, writeMayHaveApplied: true);
            case ApiException api:
                _logger.LogWarning(ex, "Maxio {Operation} failed with {Status}.", operation, (int)api.StatusCode);
                return FromStatus(api.StatusCode, ex, writeMayHaveApplied: true);
            case AuthSchemeException:
                // Raised before anything is sent: the write certainly did not happen.
                _logger.LogCritical(ex, "Maxio {Operation} could not be authenticated: credentials are missing.", operation);
                return new BillingProviderException(BillingFailureKind.Unavailable, "The billing provider is not available.", innerException: ex);
            case SdkConnectionException:
                // Includes SdkTimeoutException. The request may have reached Maxio before the connection failed.
                _logger.LogError(ex, "Maxio {Operation} lost its connection; outcome unknown.", operation);
                return new BillingProviderException(BillingFailureKind.OutcomeUnknown, "The billing provider did not confirm the request.", innerException: ex);
            case OperationCanceledException when cancellationToken.IsCancellationRequested:
                // Our budget elapsed or the caller went away mid-write: the request may still land.
                _logger.LogWarning("Maxio {Operation} was cancelled in flight; outcome unknown.", operation);
                return new BillingProviderException(BillingFailureKind.OutcomeUnknown, "The billing provider did not confirm the request in time.", innerException: ex);
            default:
                _logger.LogError(ex, "Maxio {Operation} failed unexpectedly; outcome unknown.", operation);
                return new BillingProviderException(BillingFailureKind.OutcomeUnknown, "The billing provider did not confirm the request.", innerException: ex);
        }
    }

    private static BillingProviderException FromStatus(HttpStatusCode status, Exception ex, bool writeMayHaveApplied)
    {
        var code = (int)status;
        return code switch
        {
            // Our credentials or our quota — the caller did nothing wrong.
            401 or 403 => new BillingProviderException(BillingFailureKind.Unavailable, "The billing provider is not available.", code, innerException: ex),
            429 => new BillingProviderException(BillingFailureKind.Unavailable, "The billing provider is busy; try again shortly.", code, innerException: ex),
            >= 400 and < 500 => new BillingProviderException(BillingFailureKind.Rejected, "The billing provider rejected the request.", code, innerException: ex),
            >= 500 when writeMayHaveApplied => new BillingProviderException(BillingFailureKind.OutcomeUnknown, "The billing provider did not confirm the request.", code, innerException: ex),
            _ => new BillingProviderException(BillingFailureKind.Unavailable, "The billing provider is not available.", code, innerException: ex),
        };
    }

    private void LogProviderError(string operation, HttpStatusCode status, RawError? raw, Exception ex)
    {
        _logger.LogWarning(ex, "Maxio {Operation} failed with {Status}: {ProviderBody}",
            operation, (int)status, Truncate(raw?.ReadAsString()));
    }

    private static string? Truncate(string? value) =>
        value is { Length: > 500 } ? value[..500] + "…" : value;
}
