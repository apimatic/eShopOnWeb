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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using CustomersRequests = MaxioAdvancedBilling.Requests.Customers;
using MaxioModels = MaxioAdvancedBilling.Models;
using ProductFamiliesRequests = MaxioAdvancedBilling.Requests.ProductFamilies;
using SubscriptionsRequests = MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// The only class that talks to the Maxio Advanced Billing SDK. Translates every SDK failure into
/// <see cref="BillingProviderException"/> (definite) or <see cref="BillingOutcomeUnknownException"/> (a write that
/// may have landed), so no SDK type leaks past it. Error bodies are logged here; callers only see caller-safe text.
/// </summary>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    /// <summary>Products per page requested from Maxio (the endpoint's documented maximum).</summary>
    public const int PlansPageSize = 200;

    /// <summary>Page cap for the plan listing — a bound that does not depend on the provider signalling the end.</summary>
    public const int MaxPlanPages = 5;

    /// <summary>Budget for a reconciliation re-read after an ambiguous write; deliberately not linked to the expired request budget.</summary>
    public static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(10);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    // The site's invoicing architecture does not change while the process runs; read it once.
    private readonly SemaphoreSlim _collectionMethodLock = new(1, 1);
    private MaxioModels.Enums.CollectionMethod? _invoiceCollectionMethod;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _settings.Value.ProductFamilyHandle!.Trim();
        var plans = new List<SubscriptionPlan>();
        var isPartial = false;

        for (var page = 1; ; page++)
        {
            var products = await CallAsync("ListProductsForProductFamily", async () =>
            {
                try
                {
                    return await _client.ProductFamilies.ListProductsForProductFamily(
                        new ProductFamiliesRequests.ListProductsForProductFamilyRequest
                        {
                            // "Either the product family's id or its handle prefixed with handle:"
                            ProductFamilyId = "handle:" + familyHandle,
                            Page = page,
                            PerPage = PlansPageSize,
                        },
                        cancellationToken: cancellationToken);
                }
                catch (ApiException<ListProductsForProductFamilyError> ex)
                {
                    throw ex.Error.Match<Exception>(
                        onString: message =>
                        {
                            _logger.LogError("Maxio product family 'handle:{FamilyHandle}' was not found ({Status}): {ProviderMessage}",
                                familyHandle, (int)ex.StatusCode, message);
                            return new BillingProviderException(BillingFailureKind.Misconfigured,
                                "The subscription catalog is not available.", (int)ex.StatusCode, innerException: ex);
                        },
                        otherwise: raw => FromStatus("ListProductsForProductFamily", ex.StatusCode, Array.Empty<string>(), ex));
                }
            });

            foreach (var item in products)
            {
                var product = item?.Product;
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }
                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value,
                    product.RequireCreditCard));
            }

            if (products.Count < PlansPageSize)
            {
                break; // a short (or empty) page is the provider's end of list
            }
            if (page >= MaxPlanPages)
            {
                isPartial = true;
                _logger.LogWarning("Plan listing stopped at the {MaxPages}-page cap; the plan list is partial.", MaxPlanPages);
                break;
            }
        }

        return new SubscriptionPlanCatalog(plans, isPartial);
    }

    public Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken) =>
        CallAsync<int?>("ReadCustomerByReference", async () =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new CustomersRequests.ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: cancellationToken);
                return response.Customer.Id;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null; // a definite "no customer with this reference"
            }
        });

    public async Task<int> EnsureCustomerAsync(BillingCustomerProfile profile, CancellationToken cancellationToken)
    {
        var existingId = await FindCustomerIdAsync(profile.Reference, cancellationToken);
        if (existingId is int id)
        {
            return id;
        }

        const string operation = "CreateCustomer";
        try
        {
            // SDK default retries are kept: a resend can only collide on the reference, which Maxio keeps unique
            // ("you can only create one customer for a given reference value") and which is settled below.
            var response = await _client.Customers.CreateCustomer(
                new CustomersRequests.CreateCustomerOperationRequest
                {
                    Body = new MaxioModels.CreateCustomerRequest
                    {
                        Customer = new MaxioModels.CreateCustomer
                        {
                            FirstName = profile.FirstName,
                            LastName = profile.LastName,
                            Email = profile.Email,
                            Reference = profile.Reference,
                        },
                    },
                },
                cancellationToken: cancellationToken);

            if (response.Customer.Id is int createdId)
            {
                _logger.LogInformation("Maxio customer {CustomerId} created.", createdId);
                return createdId;
            }
            return await SettleCustomerAsync(profile.Reference, "the create response carried no customer id", null);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var errors = ex.Error.Match(
                onCustomerErrorResponse1: body => ReadCustomerErrors(body.Errors),
                otherwise: _ => (IReadOnlyList<string>)Array.Empty<string>());

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // Possibly a concurrent create from another instance took the reference: re-read before failing.
                var raced = await TryFindCustomerForSettleAsync(profile.Reference);
                if (raced is int racedId)
                {
                    _logger.LogInformation("CreateCustomer returned 422 but the reference already exists as customer {CustomerId}; using it.", racedId);
                    return racedId;
                }
            }
            throw FromStatus(operation, ex.StatusCode, errors, ex);
        }
        catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
        {
            return await SettleCustomerAsync(profile.Reference, "the create response could not be read", ex);
        }
        catch (SdkConnectionException ex)
        {
            return await SettleCustomerAsync(profile.Reference, ex is SdkTimeoutException ? "the create timed out" : "the connection failed", ex);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            return await SettleCustomerAsync(profile.Reference, "the request budget expired during the create", ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(operation, ex);
        }
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string subscriptionReference,
        CancellationToken cancellationToken)
    {
        const string operation = "CreateSubscription";
        // Read before the write so a failure here is a definite "nothing sent".
        var collectionMethod = await GetInvoiceCollectionMethodAsync(cancellationToken);
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new SubscriptionsRequests.CreateSubscriptionOperationRequest
                {
                    Body = new MaxioModels.CreateSubscriptionRequest
                    {
                        Subscription = new MaxioModels.CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = subscriptionReference,
                            // The storefront captures no card: subscriptions are invoice-collected (the shopper pays
                            // the invoice) instead of auto-charged, which Maxio refuses without a payment method.
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                // Sent at most once: Maxio documents no uniqueness for a subscription reference, so the SDK must not resend.
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            return Map(response.Subscription)
                ?? await SettleSubscriptionAsync(subscriptionReference, "the create response carried no subscription", null);
        }
        catch (ApiException<CreateSubscriptionError> ex) when ((int)ex.StatusCode < 500)
        {
            // Maxio answered with a rejection: nothing was created.
            var errors = ex.Error.Match(
                onErrorListResponse1: body => body.Errors,
                otherwise: _ => (IReadOnlyList<string>)Array.Empty<string>());
            throw FromStatus(operation, ex.StatusCode, errors, ex);
        }
        catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
        {
            return await SettleSubscriptionAsync(subscriptionReference, "the create response could not be read", ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode < 500)
        {
            throw FromStatus(operation, ex.StatusCode, Array.Empty<string>(), ex);
        }
        catch (ApiException ex) when ((int)ex.StatusCode >= 500)
        {
            // 5xx on a POST: the provider may have acted before failing.
            return await SettleSubscriptionAsync(subscriptionReference, $"the create returned HTTP {(int)ex.StatusCode}", ex);
        }
        catch (SdkConnectionException ex)
        {
            return await SettleSubscriptionAsync(subscriptionReference, ex is SdkTimeoutException ? "the create timed out" : "the connection failed", ex);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            return await SettleSubscriptionAsync(subscriptionReference, "the request budget expired during the create", ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(operation, ex);
        }
    }

    public Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string subscriptionReference, CancellationToken cancellationToken) =>
        CallAsync("FindSubscription", async () =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new SubscriptionsRequests.FindSubscriptionRequest { Reference = subscriptionReference },
                    cancellationToken: cancellationToken);
                return Map(response.Subscription)
                    ?? throw new BillingProviderException(BillingFailureKind.Unavailable,
                        "The billing provider returned an unreadable subscription.");
            }
            catch (ApiException<FindSubscriptionError> ex)
            {
                return ex.Error.Match<BillingSubscription?>(
                    onNoContent: _ => null, // 404: no subscription carries this reference
                    otherwise: _ => throw FromStatus("FindSubscription", ex.StatusCode, Array.Empty<string>(), ex));
            }
        });

    public Task<BillingSubscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken) =>
        CallAsync("ReadSubscription", async () =>
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new SubscriptionsRequests.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken);
            return Map(response.Subscription)
                ?? throw new BillingProviderException(BillingFailureKind.Unavailable,
                    "The billing provider returned an unreadable subscription.");
        });

    public Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
        CallAsync<IReadOnlyList<BillingSubscription>>("ListCustomerSubscriptions", async () =>
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new CustomersRequests.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);
            return response
                .Select(item => Map(item?.Subscription))
                .Where(s => s is not null)
                .Select(s => s!)
                .ToList();
        });

    /// <summary>
    /// The invoice-style collection method valid for this site's architecture: <c>remittance</c> on Relationship
    /// Invoicing sites, <c>invoice</c> on legacy statement-based sites (per the CreateSubscription.PaymentCollectionMethod
    /// docs). Read once from <c>Sites.ReadSite</c> and cached for the process lifetime.
    /// </summary>
    private async Task<MaxioModels.Enums.CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_invoiceCollectionMethod is { } cached)
        {
            return cached;
        }

        await _collectionMethodLock.WaitAsync(cancellationToken);
        try
        {
            if (_invoiceCollectionMethod is { } raced)
            {
                return raced;
            }

            var site = await CallAsync("ReadSite", () => _client.Sites.ReadSite(cancellationToken: cancellationToken));
            var relationshipInvoicing = site.Site.RelationshipInvoicingEnabled;
            if (relationshipInvoicing is null)
            {
                _logger.LogError("Maxio ReadSite did not report relationship_invoicing_enabled; cannot choose a payment collection method.");
                throw new BillingProviderException(BillingFailureKind.Unavailable,
                    "The billing provider's site settings could not be read. Try again later.");
            }

            _invoiceCollectionMethod = relationshipInvoicing.Value
                ? MaxioModels.Enums.CollectionMethod.Remittance
                : MaxioModels.Enums.CollectionMethod.Invoice;
            _logger.LogInformation("Maxio site uses {Architecture}; subscriptions are created with payment_collection_method {CollectionMethod}.",
                relationshipInvoicing.Value ? "Relationship Invoicing" : "statement-based invoicing", _invoiceCollectionMethod.Value);
            return _invoiceCollectionMethod;
        }
        finally
        {
            _collectionMethodLock.Release();
        }
    }

    // ---------------------------------------------------------------- reconciliation (unknown outcomes)

    /// <summary>
    /// Settles an ambiguous customer create by reading the customer back by its reference. A customer that is still
    /// not there is a definite failure: repeating the create later is safe because Maxio allows one customer per reference.
    /// </summary>
    private async Task<int> SettleCustomerAsync(string reference, string reason, Exception? cause)
    {
        _logger.LogWarning(cause, "CreateCustomer outcome unknown ({Reason}); re-reading by reference.", reason);
        var found = await TryFindCustomerForSettleAsync(reference);
        if (found is int id)
        {
            _logger.LogInformation("CreateCustomer settled: customer {CustomerId} exists.", id);
            return id;
        }
        throw new BillingProviderException(BillingFailureKind.Unavailable,
            "The billing provider did not confirm the customer account. Try again.", innerException: cause);
    }

    private async Task<int?> TryFindCustomerForSettleAsync(string reference)
    {
        using var settle = new CancellationTokenSource(SettleTimeout);
        try
        {
            return await FindCustomerIdAsync(reference, settle.Token);
        }
        catch (Exception ex) when (ex is BillingProviderException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Customer re-read by reference failed.");
            return null;
        }
    }

    /// <summary>
    /// Settles an ambiguous subscription create, in the write's own catch, by looking it up by the reference that was
    /// sent. Found → the subscription. Anything else → <see cref="BillingOutcomeUnknownException"/>: a "not found"
    /// moments after an ambiguous send is not conclusive, so the caller keeps its claim and settles it later.
    /// </summary>
    private async Task<BillingSubscription> SettleSubscriptionAsync(string subscriptionReference, string reason, Exception? cause)
    {
        _logger.LogWarning(cause, "CreateSubscription outcome unknown ({Reason}); re-reading by reference {SubscriptionReference}.",
            reason, subscriptionReference);

        using var settle = new CancellationTokenSource(SettleTimeout);
        BillingSubscription? found;
        try
        {
            found = await FindSubscriptionByReferenceAsync(subscriptionReference, settle.Token);
        }
        catch (Exception ex) when (ex is BillingProviderException or OperationCanceledException)
        {
            throw new BillingOutcomeUnknownException(
                $"The subscription create could not be confirmed ({reason}); the re-read failed.", ex);
        }

        if (found is not null)
        {
            _logger.LogInformation("CreateSubscription settled: subscription {SubscriptionId} exists for reference {SubscriptionReference}.",
                found.Id, subscriptionReference);
            return found;
        }
        throw new BillingOutcomeUnknownException(
            $"The subscription create could not be confirmed ({reason}); not found by reference yet.", cause);
    }

    // ---------------------------------------------------------------- shared error ladder (RawError / transport only)

    /// <summary>
    /// Runs a call whose typed (Case A) errors, if any, are already handled inside <paramref name="call"/>, and
    /// converts every remaining SDK failure — Case B <see cref="RawError"/>, unreadable bodies, transport, auth —
    /// into a <see cref="BillingProviderException"/>. The caller's own cancellation passes through.
    /// </summary>
    private async Task<T> CallAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(operation, ex);
        }
    }

    private BillingProviderException Translate(string operation, Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> raw:
                return FromStatus(operation, raw.StatusCode, Array.Empty<string>(), raw);
            case ResponseDeserializationException unreadable:
                _logger.LogError(unreadable, "Maxio {Operation} returned HTTP {Status} with a body that could not be read as {TargetType}.",
                    operation, (int)unreadable.StatusCode, unreadable.TargetType.Name);
                return IsSuccess(unreadable.StatusCode)
                    ? new BillingProviderException(BillingFailureKind.Unavailable,
                        "The billing provider returned a response that could not be processed.", (int)unreadable.StatusCode, innerException: unreadable)
                    : FromStatus(operation, unreadable.StatusCode, Array.Empty<string>(), unreadable);
            case ApiException api:
                return FromStatus(operation, api.StatusCode, Array.Empty<string>(), api);
            case SdkTimeoutException timeout:
                _logger.LogWarning(timeout, "Maxio {Operation} did not answer within {Timeout}.", operation, timeout.Timeout);
                return new BillingProviderException(BillingFailureKind.Unavailable,
                    "The billing provider did not respond in time. Try again later.", innerException: timeout);
            case SdkConnectionException connection:
                _logger.LogWarning(connection, "Maxio {Operation} could not be reached.", operation);
                return new BillingProviderException(BillingFailureKind.Unavailable,
                    "The billing provider is unreachable. Try again later.", innerException: connection);
            case AuthSchemeException auth:
                _logger.LogError(auth, "Maxio {Operation}: credentials are missing or could not be applied.", operation);
                return new BillingProviderException(BillingFailureKind.Misconfigured,
                    "The billing provider is not available.", innerException: auth);
            default:
                _logger.LogError(ex, "Maxio {Operation} failed.", operation);
                return new BillingProviderException(BillingFailureKind.Unavailable,
                    "The billing provider request failed.", innerException: ex);
        }
    }

    /// <summary>One mapping from provider status to failure kind, used for every operation.</summary>
    private BillingProviderException FromStatus(string operation, HttpStatusCode status, IReadOnlyList<string> errors, Exception inner)
    {
        var code = (int)status;
        BillingFailureKind kind = code switch
        {
            401 or 403 => BillingFailureKind.Misconfigured, // OUR credentials — not the caller's fault
            404 => BillingFailureKind.Misconfigured,        // a site/family/record we addressed does not exist
            429 => BillingFailureKind.Unavailable,          // OUR quota
            >= 400 and < 500 => BillingFailureKind.Rejected,
            _ => BillingFailureKind.Unavailable,
        };

        if (kind == BillingFailureKind.Rejected)
        {
            _logger.LogWarning("Maxio {Operation} rejected the request with HTTP {Status}: {ProviderErrors}",
                operation, code, string.Join(" | ", errors));
        }
        else
        {
            _logger.LogError("Maxio {Operation} failed with HTTP {Status}: {ProviderErrors}",
                operation, code, string.Join(" | ", errors));
        }

        var message = kind switch
        {
            BillingFailureKind.Rejected => errors.Count > 0
                ? "The billing provider rejected the request: " + string.Join("; ", errors)
                : "The billing provider rejected the request.",
            BillingFailureKind.Misconfigured => "The billing provider is not available.",
            _ => "The billing provider is temporarily unavailable. Try again later.",
        };
        return new BillingProviderException(kind, message, code, errors, inner);
    }

    private static IReadOnlyList<string> ReadCustomerErrors(MaxioModels.AnyOf.Errors1? errors) =>
        errors is null
            ? Array.Empty<string>()
            : errors.Match<IReadOnlyList<string>>(
                onCustomerError: e => string.IsNullOrWhiteSpace(e.Customer) ? Array.Empty<string>() : new[] { e.Customer },
                onListOfString: list => list,
                otherwise: _ => Array.Empty<string>());

    private static bool IsSuccess(HttpStatusCode status) => (int)status is >= 200 and < 300;

    /// <summary>Maps a Maxio subscription; null when the payload lacks an id (treated as unreadable by callers).</summary>
    private static BillingSubscription? Map(MaxioModels.Subscription? subscription)
    {
        if (subscription?.Id is not int id)
        {
            return null;
        }
        var product = subscription.Product;
        return new BillingSubscription(
            id,
            subscription.Reference,
            product?.Handle,
            product?.Name,
            subscription.ProductPriceInCents ?? product?.PriceInCents,
            subscription.Currency,
            product?.Interval,
            product?.IntervalUnit?.Value,
            subscription.State?.Value ?? "unknown",
            // "when the next regularly scheduled attempted charge will occur"
            subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt);
    }
}
