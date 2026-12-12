using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// The single class that talks to Maxio Advanced Billing. It owns error translation (no SDK type escapes),
/// settles ambiguous writes by re-reading by reference, and logs every call without request bodies.
/// </summary>
public sealed class MaxioSubscriptionBillingGateway : ISubscriptionBillingGateway
{
    private const string PlanCacheKey = "maxio:plan-catalog";
    private const string Unavailable = "The billing service is temporarily unavailable. Please try again shortly.";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingGateway> _logger;

    // The site's invoicing architecture never changes at runtime; it is read once and kept for the process.
    private CollectionMethod? _signupCollectionMethod;

    public MaxioSubscriptionBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options,
        IMemoryCache cache, ILogger<MaxioSubscriptionBillingGateway> logger)
    {
        _client = client;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<BillingPlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(PlanCacheKey, out BillingPlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var familyHandle = _options.ProductFamilyHandle!.Trim();
        var plans = new List<BillingPlan>();
        var partial = false;
        var stopwatch = Stopwatch.StartNew();

        for (var page = 1; ; page++)
        {
            if (page > _options.MaxPlanPages)
            {
                // The last page read was full, so more products may exist beyond the cap.
                partial = true;
                _logger.LogWarning("Maxio plan listing for family {FamilyHandle} stopped at the {MaxPages}-page cap; the catalog is partial.",
                    familyHandle, _options.MaxPlanPages);
                break;
            }

            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + familyHandle,
                        Page = page,
                        PerPage = _options.PlanPageSize,
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: _ =>
                    {
                        _logger.LogError("Maxio product family {FamilyHandle} was not found (HTTP {Status}); check Maxio:ProductFamilyHandle.",
                            familyHandle, (int)ex.StatusCode);
                        return (Exception)new BillingUnavailableException("Subscription plans are not available right now.", ex);
                    },
                    otherwise: _ => TranslateReadFailure("ListProductsForProductFamily", ex, cancellationToken));
            }
            catch (Exception ex) when (IsSdkOrCancellation(ex, cancellationToken))
            {
                throw TranslateReadFailure("ListProductsForProductFamily", ex, cancellationToken);
            }

            foreach (var product in items.Select(i => i.Product))
            {
                if (product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }
                plans.Add(new BillingPlan(
                    product.Handle!,
                    string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name!,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (items.Count < _options.PlanPageSize)
            {
                break; // short (or empty) page: the end of the list
            }
        }

        var catalog = new BillingPlanCatalog(plans, partial);
        _logger.LogInformation("Maxio ListProductsForProductFamily returned {PlanCount} plans for {FamilyHandle} in {ElapsedMs} ms (partial: {IsPartial}).",
            plans.Count, familyHandle, stopwatch.ElapsedMilliseconds, partial);

        if (!partial)
        {
            _cache.Set(PlanCacheKey, catalog, _options.PlanCacheDuration);
        }
        return catalog;
    }

    // ---------------------------------------------------------------- customers

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return MapCustomer(response.Customer);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (IsSdkOrCancellation(ex, cancellationToken))
        {
            throw TranslateReadFailure("ReadCustomerByReference", ex, cancellationToken);
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        Exception ambiguity;
        try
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
                            Reference = customer.Reference,
                        },
                    },
                },
                cancellationToken: cancellationToken);

            var created = MapCustomer(response.Customer);
            if (created is not null)
            {
                _logger.LogInformation("Maxio customer {CustomerId} created for reference {Reference}.", created.Id, LogRedaction.Fingerprint(customer.Reference));
                return created;
            }
            ambiguity = new InvalidOperationException("Maxio returned a customer without an id.");
        }
        catch (ApiException<CreateCustomerError> ex) when ((int)ex.StatusCode < 500
                                                           && ex.StatusCode is not (HttpStatusCode.TooManyRequests
                                                               or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
        {
            var errors = ex.Error.Match(
                onCustomerErrorResponse1: body => ReadCustomerErrors(body),
                otherwise: _ => (IReadOnlyList<string>)Array.Empty<string>());

            // A refusal may be "reference already taken" — e.g. an earlier create of ours that landed. The
            // reference is ours alone, so an existing customer with it is the one we meant to create.
            var existing = await TryReReadCustomerAsync(customer.Reference);
            if (existing is not null)
            {
                _logger.LogInformation("Maxio refused the customer create ({Status}) but reference {Reference} already exists as customer {CustomerId}; adopting it.",
                    (int)ex.StatusCode, LogRedaction.Fingerprint(customer.Reference), existing.Id);
                return existing;
            }

            _logger.LogWarning("Maxio rejected customer create for reference {Reference}: HTTP {Status} {Errors}",
                LogRedaction.Fingerprint(customer.Reference), (int)ex.StatusCode, string.Join("; ", errors));
            throw new BillingRejectedException("The billing provider rejected the customer account.", errors,
                (int)ex.StatusCode, ex);
        }
        catch (Exception ex) when (IsAmbiguousWriteFailure(ex, cancellationToken))
        {
            ambiguity = ex;
        }
        catch (Exception ex) when (IsSdkOrCancellation(ex, cancellationToken))
        {
            throw TranslateWriteFailure("CreateCustomer", ex, cancellationToken);
        }

        // The create may have landed: settle it by the reference we sent before reporting anything.
        _logger.LogWarning(ambiguity, "Maxio customer create for reference {Reference} has an unknown outcome; re-reading by reference.",
            LogRedaction.Fingerprint(customer.Reference));
        var settled = await TryReReadCustomerAsync(customer.Reference);
        if (settled is not null)
        {
            return settled;
        }

        // Not found (or the re-read failed). Customer references are unique at Maxio, so even if the create
        // lands later, the next attempt adopts it instead of duplicating it: report a retryable failure.
        throw new BillingUnavailableException(Unavailable, ambiguity);
    }

    // ---------------------------------------------------------------- subscriptions

    public async Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return MapSubscription(response.Subscription);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            return ex.Error.Match(
                onNoContent: _ => (BillingSubscription?)null, // 404: no subscription with this reference
                otherwise: _ => throw TranslateReadFailure("FindSubscription", ex, cancellationToken));
        }
        catch (Exception ex) when (IsSdkOrCancellation(ex, cancellationToken))
        {
            throw TranslateReadFailure("FindSubscription", ex, cancellationToken);
        }
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference,
        CancellationToken cancellationToken)
    {
        var collectionMethod = await GetSignupCollectionMethodAsync(cancellationToken);

        Exception ambiguity;
        try
        {
            // Retries are off for this write: Maxio is not documented to refuse a second subscription with the
            // same reference, so a resend (even on 408/425/429/503) could create a duplicate.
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
                            // eShop captures no payment method, so the subscription is invoiced rather than
                            // charged automatically (a paid signup with automatic collection and no payment
                            // method is refused: "No payment method was on file").
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken: cancellationToken);

            var created = MapSubscription(response.Subscription);
            if (created is not null)
            {
                _logger.LogInformation("Maxio subscription {SubscriptionId} created for customer {CustomerId} on plan {PlanHandle} ({State}).",
                    created.Id, customerId, planHandle, created.State);
                return created;
            }
            ambiguity = new InvalidOperationException("Maxio returned a subscription without an id.");
        }
        catch (ApiException<CreateSubscriptionError> ex) when ((int)ex.StatusCode < 500
                                                               || ex.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            // A definite answer: 4xx (validation, auth, throttling) or 503 (not processed).
            var errors = ex.Error.Match(
                onErrorListResponse1: body => body.Errors,
                otherwise: _ => (IReadOnlyList<string>)Array.Empty<string>());

            if (ex.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                LogProviderFailure("CreateSubscription", ex);
                throw new BillingUnavailableException(Unavailable, ex);
            }

            _logger.LogWarning("Maxio rejected subscription create for reference {Reference}: HTTP {Status} {Errors}",
                LogRedaction.Fingerprint(reference), (int)ex.StatusCode, string.Join("; ", errors));
            throw new BillingRejectedException("The billing provider rejected the subscription.", errors,
                (int)ex.StatusCode, ex);
        }
        catch (Exception ex) when (IsAmbiguousWriteFailure(ex, cancellationToken))
        {
            ambiguity = ex;
        }
        catch (Exception ex) when (IsSdkOrCancellation(ex, cancellationToken))
        {
            throw TranslateWriteFailure("CreateSubscription", ex, cancellationToken);
        }

        // The create may have landed: settle by the reference we sent before reporting anything.
        _logger.LogWarning(ambiguity, "Maxio subscription create for reference {Reference} has an unknown outcome; re-reading by reference.",
            LogRedaction.Fingerprint(reference));
        using var reconcile = new CancellationTokenSource(_options.ReconciliationBudget);
        try
        {
            var found = await FindSubscriptionByReferenceAsync(reference, reconcile.Token);
            if (found is not null)
            {
                _logger.LogInformation("Settled ambiguous subscription create: reference {Reference} exists as subscription {SubscriptionId}.",
                    LogRedaction.Fingerprint(reference), found.Id);
                return found;
            }
        }
        catch (BillingException reReadFailure)
        {
            _logger.LogError(reReadFailure, "Re-read of subscription reference {Reference} failed; the outcome stays unknown.", LogRedaction.Fingerprint(reference));
        }

        // Not found yet is not proof: the create may still land. The caller records it as unknown and a later
        // request settles it by the same reference.
        throw new BillingOutcomeUnknownException(
            "The subscription request was sent but its outcome could not be confirmed yet.", ambiguity);
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken)
    {
        try
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);
            return responses
                .Select(r => MapSubscription(r.Subscription))
                .Where(s => s is not null)
                .Select(s => s!)
                .ToList();
        }
        catch (Exception ex) when (IsSdkOrCancellation(ex, cancellationToken))
        {
            throw TranslateReadFailure("ListCustomerSubscriptions", ex, cancellationToken);
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// The invoice-style collection method valid for this site's architecture: <c>remittance</c> on Relationship
    /// Invoicing sites, <c>invoice</c> on legacy statement-based sites (per the CreateSubscription
    /// <c>payment_collection_method</c> docs).
    /// </summary>
    private async Task<CollectionMethod> GetSignupCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_signupCollectionMethod is { } known)
        {
            return known;
        }

        SiteResponse site;
        try
        {
            site = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (IsSdkOrCancellation(ex, cancellationToken))
        {
            throw TranslateReadFailure("ReadSite", ex, cancellationToken);
        }

        if (site.Site.RelationshipInvoicingEnabled is not bool relationshipInvoicing)
        {
            _logger.LogError("Maxio ReadSite did not report relationship_invoicing_enabled; cannot choose a payment collection method.");
            throw new BillingUnavailableException(Unavailable);
        }

        var method = relationshipInvoicing ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        _logger.LogInformation("Maxio site uses {Architecture}; subscriptions are created with payment collection '{Method}'.",
            relationshipInvoicing ? "Relationship Invoicing" : "statement-based invoicing", method.Value);
        _signupCollectionMethod = method;
        return method;
    }

    private async Task<BillingCustomer?> TryReReadCustomerAsync(string reference)
    {
        using var reconcile = new CancellationTokenSource(_options.ReconciliationBudget);
        try
        {
            return await FindCustomerByReferenceAsync(reference, reconcile.Token);
        }
        catch (BillingException reReadFailure)
        {
            _logger.LogError(reReadFailure, "Re-read of customer reference {Reference} failed.", LogRedaction.Fingerprint(reference));
            return null;
        }
    }

    private static bool IsSdkOrCancellation(Exception ex, CancellationToken cancellationToken) =>
        ex is SdkException || (ex is OperationCanceledException && cancellationToken.IsCancellationRequested);

    /// <summary>
    /// A write failure after which the provider may still have acted: the connection failed or timed out after
    /// sending, our own budget cancelled it in flight, a 5xx other than 503, or a 2xx body we could not read.
    /// </summary>
    private static bool IsAmbiguousWriteFailure(Exception ex, CancellationToken cancellationToken) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        OperationCanceledException when cancellationToken.IsCancellationRequested => true,
        ResponseDeserializationException rde => (int)rde.StatusCode is >= 200 and < 300 or >= 500,
        ApiException api => (int)api.StatusCode >= 500 && api.StatusCode != HttpStatusCode.ServiceUnavailable,
        _ => false,
    };

    /// <summary>
    /// A write refused with a 4xx whose body did not match the documented error shape is still a refusal of
    /// the caller's request (only the detail was lost) — keep it a rejection rather than an outage.
    /// </summary>
    private Exception TranslateWriteFailure(string operation, Exception ex, CancellationToken cancellationToken)
    {
        if (ex is ResponseDeserializationException rde
            && (int)rde.StatusCode is >= 400 and < 500
            && rde.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
        {
            _logger.LogWarning(rde, "Maxio {Operation} was refused with HTTP {Status} and an unreadable error body.",
                operation, (int)rde.StatusCode);
            return new BillingRejectedException("The billing provider rejected the request.", Array.Empty<string>(),
                (int)rde.StatusCode, rde);
        }
        return TranslateReadFailure(operation, ex, cancellationToken);
    }

    /// <summary>
    /// One translation for every failure that is not handled specifically. Our own credentials, our quota and
    /// provider outages are not the caller's fault, so they all surface as "unavailable" (never as a 4xx).
    /// </summary>
    private Exception TranslateReadFailure(string operation, Exception ex, CancellationToken cancellationToken)
    {
        switch (ex)
        {
            case OperationCanceledException when cancellationToken.IsCancellationRequested:
                _logger.LogWarning("Maxio {Operation} was cancelled (request budget exhausted or client disconnected).", operation);
                return new BillingUnavailableException("The billing service did not respond in time. Please try again.", ex);
            case AuthSchemeException auth:
                _logger.LogError(auth, "Maxio {Operation} could not authenticate: credentials are missing or unusable.", operation);
                return new BillingUnavailableException(Unavailable, ex);
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio {Operation} returned an unreadable body (HTTP {Status}, target {TargetType}).",
                    operation, (int)rde.StatusCode, rde.TargetType.Name);
                return new BillingUnavailableException(Unavailable, ex);
            case ApiException api:
                LogProviderFailure(operation, api);
                return new BillingUnavailableException(Unavailable, ex);
            case SdkTimeoutException timeout:
                _logger.LogError(timeout, "Maxio {Operation} timed out after {Timeout}.", operation, timeout.Timeout);
                return new BillingUnavailableException(Unavailable, ex);
            case SdkConnectionException connection:
                _logger.LogError(connection, "Maxio {Operation} could not reach the provider.", operation);
                return new BillingUnavailableException(Unavailable, ex);
            default:
                _logger.LogError(ex, "Maxio {Operation} failed.", operation);
                return new BillingUnavailableException(Unavailable, ex);
        }
    }

    private void LogProviderFailure(string operation, ApiException ex)
    {
        var requestId = ex.Headers.TryGetValues("X-Request-Id", out var values) ? values.FirstOrDefault() : null;
        var status = (int)ex.StatusCode;
        if (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogError("Maxio {Operation} rejected our credentials (HTTP {Status}, request id {RequestId}); check Maxio:ApiKey and the site.",
                operation, status, requestId);
        }
        else if (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogError("Maxio {Operation} returned 404 (request id {RequestId}); check Maxio:Subdomain / Maxio:BaseUrl.",
                operation, requestId);
        }
        else
        {
            _logger.LogError("Maxio {Operation} failed with HTTP {Status} (request id {RequestId}).", operation, status, requestId);
        }
    }

    private static IReadOnlyList<string> ReadCustomerErrors(CustomerErrorResponse1 body)
    {
        if (body.Errors is null)
        {
            return Array.Empty<string>();
        }
        return body.Errors.Match(
            onCustomerError: e => string.IsNullOrWhiteSpace(e.Customer)
                ? (IReadOnlyList<string>)Array.Empty<string>()
                : new[] { e.Customer! },
            onListOfString: list => list,
            otherwise: _ => Array.Empty<string>());
    }

    private static BillingCustomer? MapCustomer(Customer? customer) =>
        customer?.Id is int id ? new BillingCustomer(id, customer.Reference) : null;

    private static BillingSubscription? MapSubscription(Subscription? s)
    {
        if (s?.Id is not int id)
        {
            return null;
        }
        return new BillingSubscription(
            Id: id,
            Reference: s.Reference,
            CustomerId: s.Customer?.Id,
            State: s.State?.Value ?? "unknown",
            PlanHandle: s.Product?.Handle,
            PlanName: s.Product?.Name,
            PriceInCents: s.ProductPriceInCents ?? s.Product?.PriceInCents,
            Currency: s.Currency,
            Interval: s.Product?.Interval,
            IntervalUnit: s.Product?.IntervalUnit?.Value,
            NextBillingAt: s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            ActivatedAt: s.ActivatedAt,
            CreatedAt: s.CreatedAt);
    }
}
