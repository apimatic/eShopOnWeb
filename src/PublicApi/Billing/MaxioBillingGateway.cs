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
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one class that talks to the Maxio Advanced Billing SDK. Every call goes through the same catch
/// ladder and leaves as either an application model or a <see cref="BillingProviderException"/>.
/// It does not decide budgets or repeats — <see cref="SubscriptionBillingService"/> owns those and passes
/// the token that bounds each call.
/// </summary>
public class MaxioBillingGateway
{
    /// <summary>Largest page Maxio serves for product listings (request record: <c>[Maximum(200)]</c>).</summary>
    public const int PlanPageSize = 200;

    /// <summary>Backstop for the plan page walk; hitting it marks the catalog as truncated.</summary>
    public const int MaxPlanPages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly MaxioSiteProfile _siteProfile;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        MaxioSiteProfile siteProfile,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _siteProfile = siteProfile;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    /// <summary>
    /// The non-archived products of the configured product family, walking pages until a short/empty page
    /// or the <see cref="MaxPlanPages"/> cap (then <see cref="PlanCatalog.Truncated"/> is true).
    /// </summary>
    public async Task<PlanCatalog> ListPlansAsync(CancellationToken ct)
    {
        const string op = "ListProductsForProductFamily";
        var plans = new List<BillingPlan>();
        var truncated = false;

        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages)
            {
                truncated = true;
                _logger.LogWarning("Maxio {Operation}: stopped after {MaxPages} pages; the plan list is truncated.", op, MaxPlanPages);
                break;
            }

            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlanPageSize,
                    },
                    cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: message =>
                    {
                        // 404: the configured product family does not exist on this site — our configuration, not the caller's.
                        _logger.LogError("Maxio {Operation} returned {Status}: the configured product family was not found.", op, (int)ex.StatusCode);
                        return new BillingProviderException(op, BillingFailureKind.Misconfigured,
                            "The configured subscription product family was not found at the billing provider.", ex.StatusCode, new[] { message }, ex);
                    },
                    otherwise: raw => FromStatus(op, ex, raw));
            }
            catch (SdkException ex)
            {
                throw Translate(op, ex);
            }

            foreach (var item in items)
            {
                var product = item?.Product;
                if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(new BillingPlan(
                    product.Id,
                    product.Handle!,
                    product.Name,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (items.Count < PlanPageSize)
            {
                break;
            }
        }

        return new PlanCatalog(plans, truncated);
    }

    // ---------------------------------------------------------------- customers

    /// <summary>The customer holding <paramref name="reference"/>, or null when Maxio has none (404).</summary>
    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken ct)
    {
        const string op = "ReadCustomerByReference";
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);

            var customer = response.Customer;
            // A match must carry the key we asked for — never trust "first row".
            if (customer?.Id is null || !string.Equals(customer.Reference, reference, StringComparison.Ordinal))
            {
                return null;
            }

            return new BillingCustomer(customer.Id.Value, customer.Reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // a genuine "no such customer" — never inferred from an unreadable body
        }
        catch (SdkException ex)
        {
            throw Translate(op, ex);
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(
        string reference, string email, string firstName, string lastName, CancellationToken ct)
    {
        const string op = "CreateCustomer";
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = email,
                            Reference = reference, // Maxio allows one customer per reference — the idempotency key
                        },
                    },
                },
                cancellationToken: ct);

            var customer = response.Customer;
            if (customer?.Id is null)
            {
                throw new BillingProviderException(op, BillingFailureKind.OutcomeUnknown,
                    "The billing provider returned a customer without an id.");
            }

            _logger.LogInformation("Maxio {Operation}: created customer {CustomerId} for reference {Reference}.", op, customer.Id, reference);
            return new BillingCustomer(customer.Id.Value, customer.Reference);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw ex.Error.Match(
                onCustomerErrorResponseModel: body => Rejected(op, ex, CustomerErrors(body)),
                otherwise: raw => FromStatus(op, ex, raw));
        }
        catch (SdkException ex)
        {
            throw Translate(op, ex);
        }
    }

    // ---------------------------------------------------------------- subscriptions

    /// <summary>Every subscription of the customer (Maxio returns them in one unpaged list).</summary>
    public async Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        const string op = "ListCustomerSubscriptions";
        try
        {
            var items = await _client.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct);

            return items
                .Select(i => i?.Subscription)
                .Where(s => s?.Id is not null)
                .Select(s => Map(s!))
                .ToList();
        }
        catch (SdkException ex)
        {
            throw Translate(op, ex);
        }
    }

    /// <summary>The subscription, or null when Maxio has none with that id (404).</summary>
    public async Task<BillingSubscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        const string op = "ReadSubscription";
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct);

            var subscription = response.Subscription;
            return subscription?.Id == subscriptionId ? Map(subscription) : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(op, ex);
        }
    }

    /// <summary>
    /// Creates the subscription with invoice-based collection: the shopper is invoiced rather than charged
    /// against a stored card, because this flow captures no payment method. The valid value depends on the
    /// site's invoicing architecture (<c>remittance</c> on Relationship Invoicing, <c>invoice</c> on legacy
    /// Statements), read once from the site.
    /// </summary>
    public async Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string productHandle, CancellationToken ct)
    {
        const string op = "CreateSubscription";
        var collectionMethod = await InvoiceCollectionMethodAsync(ct);
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = productHandle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                cancellationToken: ct);

            var subscription = response.Subscription;
            if (subscription?.Id is null)
            {
                throw new BillingProviderException(op, BillingFailureKind.OutcomeUnknown,
                    "The billing provider returned a subscription without an id.");
            }

            _logger.LogInformation("Maxio {Operation}: created subscription {SubscriptionId} ({Plan}) for customer {CustomerId}; state {State}.",
                op, subscription.Id, productHandle, customerId, subscription.State?.Value);
            return Map(subscription);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onErrorListResponseModel: body => Rejected(op, ex, body.Errors),
                otherwise: raw => FromStatus(op, ex, raw));
        }
        catch (SdkException ex)
        {
            throw Translate(op, ex);
        }
    }

    /// <summary>Immediate product change (no <c>product_change_delayed</c>): the subscription is on the new plan at once.</summary>
    public async Task<BillingSubscription> ChangeProductAsync(int subscriptionId, string productHandle, CancellationToken ct)
    {
        const string op = "UpdateSubscription";
        try
        {
            var response = await _client.Subscriptions.UpdateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = productHandle },
                    },
                },
                cancellationToken: ct);

            var subscription = response.Subscription;
            if (subscription?.Id is null)
            {
                throw new BillingProviderException(op, BillingFailureKind.OutcomeUnknown,
                    "The billing provider returned a subscription without an id.");
            }

            _logger.LogInformation("Maxio {Operation}: subscription {SubscriptionId} moved to {Plan}.", op, subscriptionId, productHandle);
            return Map(subscription);
        }
        catch (ApiException<UpdateSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onErrorListResponseModel: body => Rejected(op, ex, body.Errors),
                otherwise: raw => FromStatus(op, ex, raw));
        }
        catch (SdkException ex)
        {
            throw Translate(op, ex);
        }
    }

    /// <summary>Immediate cancellation (no end-of-period / scheduling fields are sent).</summary>
    public async Task<BillingSubscription> CancelSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        const string op = "CancelSubscription";
        try
        {
            var response = await _client.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new CancellationRequest
                    {
                        Subscription = new CancellationOptions { CancellationMessage = "Canceled by the shopper via eShopOnWeb." },
                    },
                },
                cancellationToken: ct);

            var subscription = response.Subscription;
            if (subscription?.Id is null)
            {
                throw new BillingProviderException(op, BillingFailureKind.OutcomeUnknown,
                    "The billing provider returned a subscription without an id.");
            }

            _logger.LogInformation("Maxio {Operation}: subscription {SubscriptionId} canceled; state {State}.", op, subscriptionId, subscription.State?.Value);
            return Map(subscription);
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onCancelSubscriptionErrorResponse: body => Rejected(op, ex, body.Match(
                    onErrorListResponseModel: list => list.Errors,
                    onSingleErrorResponseModel: single => new[] { single.Error },
                    otherwise: json => new[] { json.ToString() })),
                onNoContent: raw => FromStatus(op, ex, raw),
                otherwise: raw => FromStatus(op, ex, raw));
        }
        catch (SdkException ex)
        {
            throw Translate(op, ex);
        }
    }

    // ---------------------------------------------------------------- site

    /// <summary>
    /// The invoice-based collection method valid for this site's architecture; null (site default) only if the
    /// site does not report its architecture.
    /// </summary>
    private async Task<MaxioAdvancedBilling.Models.Enums.CollectionMethod?> InvoiceCollectionMethodAsync(CancellationToken ct)
    {
        if (!_siteProfile.Loaded)
        {
            await _siteProfile.LoadLock.WaitAsync(ct);
            try
            {
                if (!_siteProfile.Loaded)
                {
                    const string op = "ReadSite";
                    try
                    {
                        var response = await _client.Sites.ReadSite(cancellationToken: ct);
                        _siteProfile.RelationshipInvoicingEnabled = response.Site.RelationshipInvoicingEnabled;
                        _siteProfile.Loaded = true;
                        _logger.LogInformation("Maxio site: relationship invoicing {RelationshipInvoicing}.",
                            _siteProfile.RelationshipInvoicingEnabled?.ToString() ?? "not reported");
                    }
                    catch (SdkException ex)
                    {
                        throw Translate(op, ex);
                    }
                }
            }
            finally
            {
                _siteProfile.LoadLock.Release();
            }
        }

        return _siteProfile.RelationshipInvoicingEnabled switch
        {
            true => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
            false => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice,
            null => null,
        };
    }

    // ---------------------------------------------------------------- mapping

    private static BillingSubscription Map(Subscription s) => new(
        s.Id!.Value,
        s.State?.Value,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents,
        s.Currency,
        s.Product?.Interval,
        s.Product?.IntervalUnit?.Value,
        s.CurrentPeriodEndsAt,
        s.NextAssessmentAt,
        s.CreatedAt,
        s.ActivatedAt,
        s.CanceledAt,
        s.NextProductHandle,
        s.Customer?.Id,
        s.Customer?.Reference);

    private static IReadOnlyList<string> CustomerErrors(CustomerErrorResponseModel body) =>
        body.Errors is null
            ? Array.Empty<string>()
            : body.Errors.Match(
                onCustomerError: e => string.IsNullOrEmpty(e.Customer) ? Array.Empty<string>() : new[] { e.Customer! },
                onListOfString: list => list,
                otherwise: json => new[] { json.ToString() });

    private BillingProviderException Rejected(string op, ApiException ex, IReadOnlyList<string> errors)
    {
        _logger.LogWarning("Maxio {Operation} rejected the request with {Status}: {Errors}", op, (int)ex.StatusCode, string.Join("; ", errors));
        return new BillingProviderException(op, KindFor(ex.StatusCode),
            errors.Count > 0 ? string.Join(" ", errors) : "The billing provider rejected the request.",
            ex.StatusCode, errors, ex);
    }

    private BillingProviderException FromStatus(string op, ApiException ex, RawError raw)
    {
        var kind = KindFor(ex.StatusCode);
        var body = Truncate(SafeRead(raw));
        if (kind is BillingFailureKind.ProviderError or BillingFailureKind.Throttled or BillingFailureKind.Misconfigured)
        {
            // 429/5xx bodies carry Maxio's support reference; there is no documented request-id header.
            _logger.LogWarning("Maxio {Operation} failed with {Status}: {Body}", op, (int)ex.StatusCode, body);
        }
        else
        {
            _logger.LogWarning("Maxio {Operation} failed with {Status}.", op, (int)ex.StatusCode);
        }

        return new BillingProviderException(op, kind, MessageFor(kind), ex.StatusCode, null, ex);
    }

    /// <summary>The shared ladder for everything an operation's typed catch did not handle.</summary>
    private BillingProviderException Translate(string op, SdkException ex)
    {
        switch (ex)
        {
            case ApiException<RawError> raw:
                return FromStatus(op, raw, raw.Error);

            case ResponseDeserializationException rde:
                // 2xx: the call may have succeeded and we cannot read the result → unknown.
                // non-2xx: the provider refused; only the error detail was lost → keep the status.
                _logger.LogError(rde, "Maxio {Operation} returned {Status} with a body that could not be read as {TargetType}.", op, (int)rde.StatusCode, rde.TargetType?.Name);
                var isSuccess = (int)rde.StatusCode is >= 200 and < 300;
                return new BillingProviderException(op,
                    isSuccess ? BillingFailureKind.OutcomeUnknown : KindFor(rde.StatusCode),
                    "The billing provider returned a response that could not be processed.", rde.StatusCode, null, rde);

            case ApiException api:
                _logger.LogWarning("Maxio {Operation} failed with {Status}.", op, (int)api.StatusCode);
                return new BillingProviderException(op, KindFor(api.StatusCode), MessageFor(KindFor(api.StatusCode)), api.StatusCode, null, api);

            case SdkTimeoutException timeout:
                _logger.LogError(timeout, "Maxio {Operation} did not answer within {Timeout}.", op, timeout.Timeout);
                return new BillingProviderException(op, BillingFailureKind.OutcomeUnknown,
                    "The billing provider did not answer in time.", null, null, timeout);

            case SdkConnectionException connection:
                _logger.LogError(connection, "Maxio {Operation} could not be reached.", op);
                return new BillingProviderException(op, BillingFailureKind.OutcomeUnknown,
                    "The billing provider could not be reached.", null, null, connection);

            case AuthSchemeException auth:
                _logger.LogError(auth, "Maxio {Operation}: credentials are missing or could not be applied.", op);
                return new BillingProviderException(op, BillingFailureKind.Misconfigured,
                    MessageFor(BillingFailureKind.Misconfigured), null, null, auth);

            default:
                _logger.LogError(ex, "Maxio {Operation} failed.", op);
                return new BillingProviderException(op, BillingFailureKind.ProviderError,
                    MessageFor(BillingFailureKind.ProviderError), null, null, ex);
        }
    }

    private static BillingFailureKind KindFor(HttpStatusCode status) => (int)status switch
    {
        401 or 403 => BillingFailureKind.Misconfigured,
        404 => BillingFailureKind.NotFound,
        429 => BillingFailureKind.Throttled,
        >= 400 and < 500 => BillingFailureKind.Rejected,
        _ => BillingFailureKind.ProviderError,
    };

    private static string MessageFor(BillingFailureKind kind) => kind switch
    {
        BillingFailureKind.Rejected => "The billing provider rejected the request.",
        BillingFailureKind.NotFound => "The billing provider has no such record.",
        BillingFailureKind.Misconfigured => "The billing provider is unavailable.",
        BillingFailureKind.Throttled => "The billing provider is busy; try again shortly.",
        BillingFailureKind.OutcomeUnknown => "The billing provider did not confirm the outcome.",
        _ => "The billing provider failed to process the request.",
    };

    private static string SafeRead(RawError raw)
    {
        try
        {
            return raw.ReadAsString();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string Truncate(string value) => value.Length <= 500 ? value : value.Substring(0, 500) + "…";
}
