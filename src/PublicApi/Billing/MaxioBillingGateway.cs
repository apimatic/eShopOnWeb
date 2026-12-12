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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place that talks to the Maxio SDK. It owns:
/// <list type="bullet">
/// <item>the total time budget for one inbound request (a single deadline shared by every call in the scope);</item>
/// <item>write safety: writes are sent with retries off and are never tied to the caller's disconnect;</item>
/// <item>the catch ladder that turns every SDK failure into a caller-safe <see cref="BillingException"/>.</item>
/// </list>
/// SDK types never leave this class.
/// </summary>
public sealed class MaxioBillingGateway : IDisposable
{
    /// <summary>Maxio's maximum page size for product listings.</summary>
    public const int ProductPageSize = 200;

    private static readonly RequestOptions SingleSend = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;
    private readonly CancellationTokenSource _budget;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _cache = cache;
        _settings = settings.Value;
        _logger = logger;
        _budget = new CancellationTokenSource(_settings.RequestBudget);
    }

    public void Dispose() => _budget.Dispose();

    // ---------------------------------------------------------------- reads

    /// <summary>One page of the configured product family's products (non-archived only, plus the raw page size).</summary>
    public Task<PlanPage> ListPlansPageAsync(int page, CancellationToken callerToken) =>
        ReadAsync("ListProductsForProductFamily", callerToken, async token =>
        {
            try
            {
                var products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = ProductPageSize,
                    },
                    cancellationToken: token);

                var plans = products
                    .Select(p => p.Product)
                    .Where(p => p is not null && p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
                    .Select(p => new SubscriptionPlan(
                        p.Handle!,
                        string.IsNullOrWhiteSpace(p.Name) ? p.Handle! : p.Name!,
                        p.Description,
                        p.PriceInCents ?? 0,
                        p.Interval,
                        p.IntervalUnit?.Value))
                    .ToList();
                return new PlanPage(plans, products.Count);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: _ =>
                    {
                        // 404: the configured family does not exist on this site — a deployment fault, not the caller's.
                        _logger.LogError("Maxio product family configured in Maxio:ProductFamilyHandle was not found (HTTP {Status}).", (int)ex.StatusCode);
                        return new BillingException(BillingErrorKind.Unavailable, "The subscription catalog is not available.", ex, ex.StatusCode);
                    },
                    otherwise: raw => FromStatus("ListProductsForProductFamily", ex, raw, isWrite: false));
            }
        });

    /// <summary>
    /// The payment collection method a subscription without a payment method must use on this site: Maxio refuses
    /// automatic collection with no payment method on file ("No payment method was on file…", createSubscription.19),
    /// so subscribers are invoiced — <c>remittance</c> on Relationship Invoicing sites, <c>invoice</c> on legacy
    /// Statements sites (CollectionMethod docs; createSubscription.1/.6/.40). Cached in-process for an hour.
    /// </summary>
    public async Task<string> GetInvoiceCollectionMethodAsync(CancellationToken callerToken) =>
        (await ResolveInvoiceCollectionMethodAsync(callerToken)).Value;

    private async Task<CollectionMethod> ResolveInvoiceCollectionMethodAsync(CancellationToken callerToken)
    {
        var cacheKey = "maxio:collection-method:" + (_settings.BaseUrl ?? _settings.Subdomain);
        if (_cache.TryGetValue(cacheKey, out CollectionMethod? cached) && cached is not null)
        {
            return cached;
        }

        var method = await ReadAsync("ReadSite", callerToken, async token =>
        {
            var response = await _client.Sites.ReadSite(cancellationToken: token);
            // bool? — null takes the Statements branch (a Relationship Invoicing site that omits it would 422, surfaced to the caller).
            return response.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        });

        _cache.Set(cacheKey, method, TimeSpan.FromHours(1));
        return method;
    }

    /// <summary>The customer with this reference, or null when Maxio has none.</summary>
    public Task<BillingCustomerRecord?> FindCustomerByReferenceAsync(string reference, CancellationToken callerToken, bool reconcile = false) =>
        ReadAsync("ReadCustomerByReference", callerToken, async token =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: token);

                var id = response.Customer?.Id
                    ?? throw new BillingException(BillingErrorKind.Unavailable, "Billing returned an incomplete customer record.");
                return new BillingCustomerRecord(id, response.Customer.Reference);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return (BillingCustomerRecord?)null; // UNVERIFIED in the contract sheet: a miss is answered with 404
            }
        }, reconcile);

    /// <summary>The subscription with this reference, or null when Maxio has none.</summary>
    public Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken callerToken, bool reconcile = false) =>
        ReadAsync("FindSubscription", callerToken, async token =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: token);

                return response.Subscription is { Id: not null } subscription ? Map(subscription) : null;
            }
            catch (ApiException<FindSubscriptionError> ex)
            {
                return ex.Error.Match<BillingSubscription?>(
                    onNoContent: _ => null, // 404: no subscription carries this reference
                    otherwise: raw => throw FromStatus("FindSubscription", ex, raw, isWrite: false));
            }
        }, reconcile);

    /// <summary>All subscriptions Maxio holds for a customer.</summary>
    public Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken callerToken, bool reconcile = false) =>
        ReadAsync("ListCustomerSubscriptions", callerToken, async token =>
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token);

            return (IReadOnlyList<BillingSubscription>)responses
                .Select(r => r.Subscription)
                .Where(s => s is { Id: not null })
                .Select(s => Map(s!))
                .ToList();
        }, reconcile);

    // ---------------------------------------------------------------- writes

    /// <summary>
    /// Creates a customer. Sent once (no SDK resend). A failure with <see cref="BillingException.OutcomeUnknown"/>
    /// means the customer may exist: settle it with <see cref="FindCustomerByReferenceAsync"/>.
    /// </summary>
    public Task<BillingCustomerRecord> CreateCustomerAsync(string reference, string email, string firstName, string lastName) =>
        WriteAsync("CreateCustomer", async token =>
        {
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
                    requestOptions: SingleSend,
                    cancellationToken: token);

                var id = response.Customer?.Id
                    ?? throw new BillingException(BillingErrorKind.Unavailable, "Billing returned an incomplete customer record.", outcomeUnknown: true);
                _logger.LogInformation("Maxio customer {CustomerId} created for reference {CustomerReference}.", id, reference);
                return new BillingCustomerRecord(id, response.Customer.Reference);
            }
            catch (ApiException<CreateCustomerError> ex)
            {
                throw ex.Error.Match(
                    onCustomerErrorResponse1: body => Rejected("CreateCustomer", ex, CustomerErrors(body)),
                    otherwise: raw => FromStatus("CreateCustomer", ex, raw, isWrite: true));
            }
        });

    /// <summary>
    /// Creates a subscription for an existing customer. Sent once (no SDK resend). A failure with
    /// <see cref="BillingException.OutcomeUnknown"/> means it may exist: settle it by <paramref name="reference"/>.
    /// </summary>
    public async Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference)
    {
        // Resolved (normally from cache) BEFORE the write: a failure here means nothing was sent.
        var collectionMethod = await ResolveInvoiceCollectionMethodAsync(CancellationToken.None);

        return await WriteAsync("CreateSubscription", async token =>
        {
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
                                PaymentCollectionMethod = collectionMethod,
                            },
                        },
                    },
                    requestOptions: SingleSend,
                    cancellationToken: token);

                if (response.Subscription is not { Id: not null } subscription)
                {
                    // 2xx without a usable subscription: Maxio acted, but we cannot tell what it made.
                    throw new BillingException(BillingErrorKind.Unavailable, "Billing returned an incomplete subscription record.", outcomeUnknown: true);
                }

                _logger.LogInformation("Maxio subscription {SubscriptionId} created with reference {SubscriptionReference}, state {State}.",
                    subscription.Id, reference, subscription.State?.Value);
                return Map(subscription);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                throw ex.Error.Match(
                    onErrorListResponse1: body => Rejected("CreateSubscription", ex, body.Errors),
                    otherwise: raw => FromStatus("CreateSubscription", ex, raw, isWrite: true));
            }
        });
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>
    /// A read: bounded by the request budget AND the caller's own cancellation (a disconnected client stops it).
    /// A reconciliation read gets its own short budget, so it can still run after a write used up the request's.
    /// </summary>
    private async Task<T> ReadAsync<T>(string operation, CancellationToken callerToken, Func<CancellationToken, Task<T>> call, bool reconcile = false)
    {
        using var reconcileBudget = reconcile ? new CancellationTokenSource(_settings.ReconcileTimeout) : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            (reconcileBudget ?? _budget).Token,
            reconcile ? CancellationToken.None : callerToken);
        try
        {
            return await call(linked.Token);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested || reconcile)
        {
            _logger.LogWarning("Maxio {Operation} exceeded its time budget.", operation);
            throw new BillingException(BillingErrorKind.Timeout, "The billing service did not answer in time.", ex);
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: false);
        }
    }

    /// <summary>
    /// A write: bounded by the request budget only — deliberately NOT by the caller's disconnect, so a closed
    /// browser tab cannot cut a write in half. Every way it can end without a definite answer is reported
    /// as <see cref="BillingException.OutcomeUnknown"/>, never as a plain failure.
    /// </summary>
    private async Task<T> WriteAsync<T>(string operation, Func<CancellationToken, Task<T>> call)
    {
        try
        {
            return await call(_budget.Token);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning("Maxio {Operation} exceeded the request budget; outcome unknown.", operation);
            throw new BillingException(BillingErrorKind.Timeout, "The billing service did not answer in time.", ex, outcomeUnknown: true);
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: true);
        }
    }

    private BillingException Rejected(string operation, ApiException ex, IReadOnlyList<string> errors)
    {
        _logger.LogWarning("Maxio {Operation} rejected the request (HTTP {Status}): {Errors}", operation, (int)ex.StatusCode, string.Join("; ", errors));
        return new BillingException(BillingErrorKind.Rejected, "Billing rejected the request.", ex, ex.StatusCode, errors);
    }

    private static IReadOnlyList<string> CustomerErrors(CustomerErrorResponse1 body)
    {
        if (body.Errors is null) return Array.Empty<string>();
        if (body.Errors.TryGetListOfString(out var list)) return list;
        if (body.Errors.TryGetCustomerError(out var error) && !string.IsNullOrWhiteSpace(error.Customer)) return new[] { error.Customer };
        return Array.Empty<string>();
    }

    /// <summary>Shared ladder for the failures that carry no operation-specific body.</summary>
    private BillingException Translate(string operation, SdkException ex, bool isWrite)
    {
        switch (ex)
        {
            case ApiException<RawError> raw:
                return FromStatus(operation, raw, raw.Error, isWrite);

            case ResponseDeserializationException unreadable:
            {
                var status = (int)unreadable.StatusCode;
                if (status is >= 400 and < 500 && status is not 401 and not 403 and not 429)
                {
                    // Maxio refused the request; only the error detail was lost.
                    _logger.LogWarning(ex, "Maxio {Operation} rejected the request (HTTP {Status}) with an unreadable body.", operation, status);
                    return new BillingException(BillingErrorKind.Rejected, "Billing rejected the request.", ex, unreadable.StatusCode);
                }

                _logger.LogError(ex, "Maxio {Operation} returned an unreadable body (HTTP {Status}).", operation, status);
                return new BillingException(BillingErrorKind.Unavailable, "The billing service returned a response that could not be processed.", ex,
                    unreadable.StatusCode, outcomeUnknown: isWrite && (status < 400 || status >= 500));
            }

            case ApiException api:
                return FromStatus(operation, api, raw: null, isWrite);

            case SdkTimeoutException timeout:
                _logger.LogWarning(ex, "Maxio {Operation} timed out after {Timeout}.", operation, timeout.Timeout);
                return new BillingException(BillingErrorKind.Timeout, "The billing service did not answer in time.", ex, outcomeUnknown: isWrite);

            case SdkConnectionException:
                _logger.LogError(ex, "Maxio {Operation} could not be reached.", operation);
                return new BillingException(BillingErrorKind.Unavailable, "The billing service is unreachable.", ex, outcomeUnknown: isWrite);

            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {Operation} failed: credentials are missing or could not be applied.", operation);
                return new BillingException(BillingErrorKind.Unavailable, "The billing service is not available.", ex);

            default:
                _logger.LogError(ex, "Maxio {Operation} failed.", operation);
                return new BillingException(BillingErrorKind.Unavailable, "The billing service is not available.", ex, outcomeUnknown: isWrite);
        }
    }

    private BillingException FromStatus(string operation, ApiException ex, RawError? raw, bool isWrite)
    {
        var status = (int)ex.StatusCode;
        var body = Truncate(SafeRead(raw));

        if (status is 401 or 403)
        {
            // OUR credentials: the caller did nothing wrong. Maxio did not process the request.
            _logger.LogError("Maxio {Operation} refused our credentials (HTTP {Status}). Check Maxio:ApiKey / Maxio:Subdomain.", operation, status);
            return new BillingException(BillingErrorKind.Unavailable, "The billing service is not available.", ex, ex.StatusCode);
        }

        if (status == 429)
        {
            // OUR quota. Maxio states it did not process the request; its body carries a tracking id.
            _logger.LogWarning("Maxio {Operation} throttled the request (HTTP 429): {Body}", operation, body);
            return new BillingException(BillingErrorKind.Unavailable, "The billing service is busy. Please retry shortly.", ex, ex.StatusCode);
        }

        if (status is >= 400 and < 500)
        {
            _logger.LogWarning("Maxio {Operation} rejected the request (HTTP {Status}): {Body}", operation, status, body);
            return new BillingException(BillingErrorKind.Rejected, "Billing rejected the request.", ex, ex.StatusCode);
        }

        _logger.LogError("Maxio {Operation} failed (HTTP {Status}): {Body}", operation, status, body);
        return new BillingException(BillingErrorKind.Unavailable, "The billing service is not available.", ex, ex.StatusCode,
            outcomeUnknown: isWrite && status >= 500);
    }

    private static string? SafeRead(RawError? raw)
    {
        try
        {
            return raw?.ReadAsString();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? Truncate(string? value) =>
        value is null ? null : value.Length <= 500 ? value : value[..500];

    private static BillingSubscription Map(Subscription s) => new(
        s.Id!.Value,
        s.Reference,
        s.Product?.Handle,
        s.Product?.Name,
        s.State?.Value,
        s.ProductPriceInCents,
        s.Currency,
        s.Product?.Interval,
        s.Product?.IntervalUnit?.Value,
        // "When the next regularly scheduled attempted charge will occur"; next_assessment_at diverges only on retries.
        s.CurrentPeriodEndsAt ?? s.NextAssessmentAt,
        s.CreatedAt);
}
