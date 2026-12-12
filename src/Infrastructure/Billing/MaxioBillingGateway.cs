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
/// <see cref="ISubscriptionBillingGateway"/> backed by Maxio Advanced Billing. This class is the single boundary
/// where SDK exceptions are translated into the application's <see cref="BillingException"/>s, and where the
/// outcome of an ambiguous write is settled by re-reading Maxio by the reference that was sent.
/// </summary>
public sealed class MaxioBillingGateway : ISubscriptionBillingGateway
{
    /// <summary>Largest page Maxio serves for product listings.</summary>
    public const int ProductPageSize = 200;

    /// <summary>
    /// Fresh budget for the re-read that settles an ambiguous write. It deliberately does not reuse the caller's
    /// token: that token may be exactly what cut the write short.
    /// </summary>
    internal static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(20);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
        // Validated at startup (MaxioOptionsValidator), so a known value is guaranteed here.
        MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(_options.PaymentCollectionMethod.Trim(), out _paymentCollectionMethod);
    }

    private readonly MaxioAdvancedBilling.Models.Enums.CollectionMethod? _paymentCollectionMethod;

    public string ProductFamilyHandle => _options.ProductFamilyHandle!.Trim();

    public async Task<PlanCatalog> GetPlanCatalogAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        var truncated = false;

        for (var page = 1; ; page++)
        {
            IReadOnlyList<ProductResponse> batch;
            try
            {
                batch = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + ProductFamilyHandle,
                        Page = page,
                        PerPage = ProductPageSize,
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: _ =>
                    {
                        _logger.LogError("Maxio product family '{ProductFamilyHandle}' was not found (HTTP {StatusCode}). Check Maxio:ProductFamilyHandle.",
                            ProductFamilyHandle, (int)ex.StatusCode);
                        return (Exception)new BillingUnavailableException("Subscription plans are not available right now.", isTransient: false, (int)ex.StatusCode, ex);
                    },
                    otherwise: raw => TranslateReadFailure(ex, "list plans", raw));
            }
            catch (SdkException ex)
            {
                throw TranslateReadFailure(ex, "list plans");
            }

            foreach (var product in batch.Select(r => r?.Product))
            {
                if (product?.Handle is null || product.ArchivedAt is not null)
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
                    RequiresPaymentMethod: product.RequireCreditCard == true));
            }

            if (batch.Count < ProductPageSize)
            {
                break;
            }

            if (page >= _options.MaxPlanPages)
            {
                truncated = true;
                _logger.LogWarning("Plan catalogue for product family '{ProductFamilyHandle}' was truncated at {Pages} pages.", ProductFamilyHandle, page);
                break;
            }
        }

        return new PlanCatalog(ProductFamilyHandle, plans, truncated);
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        CustomerResponse response;
        try
        {
            response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Only a 404 means "no such customer". Any other failure is a failure, never an absence —
            // treating it as absent would create a second customer.
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw TranslateReadFailure(ex, "read customer by reference", ex.Error);
        }
        catch (SdkException ex)
        {
            throw TranslateReadFailure(ex, "read customer by reference");
        }

        return ToBillingCustomer(response.Customer)
            ?? throw Unreadable("read customer by reference");
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        var request = new CreateCustomerOperationRequest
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
        };

        try
        {
            var response = await _client.Customers.CreateCustomer(request, cancellationToken: cancellationToken);
            return ToBillingCustomer(response.Customer)
                ?? await SettleCustomerAsync(customer.Reference, cause: null);
        }
        catch (ApiException<CreateCustomerError> ex) when (IsClientError(ex.StatusCode))
        {
            var errors = ex.Error.Match(
                onCustomerErrorResponse1: body => ErrorMessages(body.Errors),
                otherwise: raw => Array.Empty<string>());

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // Maxio does not state how it answers a duplicate reference: if the customer exists, that is success.
                var existing = await TryReReadCustomerAsync(customer.Reference);
                if (existing is not null)
                {
                    _logger.LogInformation("CreateCustomer was refused (422) but customer {BillingCustomerId} already exists for the reference; reusing it.", existing.Id);
                    return existing;
                }

                _logger.LogWarning("Maxio rejected customer creation (HTTP 422): {Errors}", string.Join("; ", errors));
                throw new BillingRequestRejectedException("The billing system rejected the customer record.", errors, (int)ex.StatusCode, ex);
            }

            throw TranslateReadFailure(ex, "create customer");
        }
        catch (Exception ex) when (IsAmbiguousWriteFailure(ex))
        {
            return await SettleCustomerAsync(customer.Reference, ex);
        }
        catch (SdkException ex)
        {
            throw TranslateReadFailure(ex, "create customer");
        }
    }

    public async Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, int billingCustomerId, CancellationToken cancellationToken)
    {
        SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            var notFound = ex.Error.Match(onNoContent: _ => true, otherwise: _ => false);
            if (notFound)
            {
                return null;
            }

            throw TranslateReadFailure(ex, "find subscription by reference");
        }
        catch (SdkException ex)
        {
            throw TranslateReadFailure(ex, "find subscription by reference");
        }

        // A 2xx without a readable subscription is not "absent" — never turn an unreadable answer into a create.
        var subscription = ToBillingSubscription(response.Subscription) ?? throw Unreadable("find subscription by reference");
        if (subscription.CustomerId is int ownerId && ownerId != billingCustomerId)
        {
            _logger.LogError("Subscription reference {SubscriptionReference} belongs to customer {OwnerId}, not {BillingCustomerId}.", reference, ownerId, billingCustomerId);
            throw new BillingUnavailableException("The subscription could not be verified for this account.", isTransient: false);
        }

        return subscription;
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(int billingCustomerId, string planHandle, string reference, CancellationToken cancellationToken)
    {
        var request = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = planHandle,
                    CustomerId = billingCustomerId,
                    Reference = reference,
                    // No card is captured by this storefront; without this Maxio refuses a paid signup
                    // ("No payment method was on file ...").
                    PaymentCollectionMethod = _paymentCollectionMethod,
                },
            },
        };

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(request, cancellationToken: cancellationToken);
            return ToBillingSubscription(response.Subscription)
                ?? await SettleSubscriptionAsync(reference, billingCustomerId, cause: null);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (IsClientError(ex.StatusCode))
        {
            var errors = ex.Error.Match(
                onErrorListResponse1: body => body.Errors ?? Array.Empty<string>(),
                otherwise: raw => Array.Empty<string>());

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                _logger.LogWarning("Maxio rejected subscription {SubscriptionReference} (HTTP 422): {Errors}", reference, string.Join("; ", errors));
                throw new BillingRequestRejectedException("The billing system rejected the subscription.", errors, (int)ex.StatusCode, ex);
            }

            throw TranslateReadFailure(ex, "create subscription");
        }
        catch (Exception ex) when (IsAmbiguousWriteFailure(ex))
        {
            return await SettleSubscriptionAsync(reference, billingCustomerId, ex);
        }
        catch (SdkException ex)
        {
            throw TranslateReadFailure(ex, "create subscription");
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(int billingCustomerId, CancellationToken cancellationToken)
    {
        IReadOnlyList<SubscriptionResponse> responses;
        try
        {
            responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = billingCustomerId },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex)
        {
            throw TranslateReadFailure(ex, "list customer subscriptions", ex.Error);
        }
        catch (SdkException ex)
        {
            throw TranslateReadFailure(ex, "list customer subscriptions");
        }

        return responses
            .Select(r => ToBillingSubscription(r?.Subscription))
            .Where(s => s is not null)
            .Select(s => s!)
            .ToList();
    }

    // ---- Unknown-outcome settlement -------------------------------------------------------------------------

    /// <summary>
    /// A write may have reached Maxio even though we did not get a usable answer: the connection dropped or timed
    /// out after sending, Maxio answered 5xx, a 2xx body could not be read, or our budget cancelled the call
    /// mid-flight. Those outcomes are settled by re-reading, never reported as failures.
    /// </summary>
    private static bool IsAmbiguousWriteFailure(Exception ex) => ex switch
    {
        ResponseDeserializationException rde => (int)rde.StatusCode is >= 200 and < 300 or >= 500,
        ApiException api => (int)api.StatusCode >= 500,
        SdkConnectionException => true, // includes SdkTimeoutException
        OperationCanceledException => true,
        _ => false,
    };

    private async Task<BillingCustomer> SettleCustomerAsync(string reference, Exception? cause)
    {
        _logger.LogWarning(cause, "CreateCustomer outcome unconfirmed for reference {CustomerReference}; re-reading Maxio by reference.", reference);
        using var budget = new CancellationTokenSource(ReconcileBudget);
        BillingCustomer? found;
        try
        {
            found = await FindCustomerByReferenceAsync(reference, budget.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogError(ex, "Could not settle CreateCustomer for reference {CustomerReference}; recorded as unknown.", reference);
            throw new BillingOutcomeUnknownException("The customer record could not be confirmed.", reference, cause);
        }

        if (found is not null)
        {
            _logger.LogInformation("Settled CreateCustomer for reference {CustomerReference}: customer {BillingCustomerId} exists.", reference, found.Id);
            return found;
        }

        _logger.LogWarning("Settled CreateCustomer for reference {CustomerReference}: not created.", reference);
        throw new BillingUnavailableException("The billing system did not create the customer record. Please try again.", isTransient: true, StatusOf(cause), cause);
    }

    private async Task<BillingCustomer?> TryReReadCustomerAsync(string reference)
    {
        using var budget = new CancellationTokenSource(ReconcileBudget);
        try
        {
            return await FindCustomerByReferenceAsync(reference, budget.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Re-read of customer reference {CustomerReference} after a 422 failed.", reference);
            return null;
        }
    }

    private async Task<BillingSubscription> SettleSubscriptionAsync(string reference, int billingCustomerId, Exception? cause)
    {
        _logger.LogWarning(cause, "CreateSubscription outcome unconfirmed for reference {SubscriptionReference}; re-reading Maxio by reference.", reference);
        using var budget = new CancellationTokenSource(ReconcileBudget);
        BillingSubscription? found;
        try
        {
            found = await FindSubscriptionByReferenceAsync(reference, billingCustomerId, budget.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogError(ex, "Could not settle CreateSubscription for reference {SubscriptionReference}; recorded as unknown.", reference);
            throw new BillingOutcomeUnknownException("The subscription could not be confirmed yet.", reference, cause);
        }

        if (found is not null)
        {
            _logger.LogInformation("Settled CreateSubscription for reference {SubscriptionReference}: subscription {SubscriptionId} exists.", reference, found.Id);
            return found;
        }

        _logger.LogWarning("Settled CreateSubscription for reference {SubscriptionReference}: not created.", reference);
        throw new BillingUnavailableException("The billing system did not create the subscription. Please try again.", isTransient: true, StatusOf(cause), cause);
    }

    // ---- Failure translation --------------------------------------------------------------------------------

    /// <summary>
    /// Translates a failure that definitely did not change anything at Maxio. Our own credential, quota or
    /// configuration problems are never reported to the shopper as their fault.
    /// </summary>
    private BillingException TranslateReadFailure(SdkException ex, string operation, RawError? raw = null)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio {Operation} returned a response that could not be read (HTTP {StatusCode}, target {TargetType}).",
                    operation, (int)rde.StatusCode, rde.TargetType.Name);
                return new BillingUnavailableException("The billing system returned a response that could not be processed.", isTransient: false, (int)rde.StatusCode, ex);

            case ApiException api when api.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                _logger.LogError("Maxio {Operation} refused our credentials (HTTP {StatusCode}). Check Maxio:ApiKey and Maxio:Subdomain/Maxio:BaseUrl.",
                    operation, (int)api.StatusCode);
                return new BillingUnavailableException("The billing system is not available right now.", isTransient: false, (int)api.StatusCode, ex);

            case ApiException api when api.StatusCode == HttpStatusCode.TooManyRequests:
                _logger.LogWarning("Maxio {Operation} was rate limited (HTTP 429): {Body}", operation, Describe(raw));
                return new BillingUnavailableException("The billing system is busy. Please retry shortly.", isTransient: true, 429, ex);

            case ApiException api when (int)api.StatusCode >= 500:
                _logger.LogError("Maxio {Operation} failed with HTTP {StatusCode}: {Body}", operation, (int)api.StatusCode, Describe(raw));
                return new BillingUnavailableException("The billing system is temporarily unavailable. Please retry shortly.", isTransient: true, (int)api.StatusCode, ex);

            case ApiException api:
                _logger.LogError("Maxio {Operation} failed with HTTP {StatusCode}: {Body}", operation, (int)api.StatusCode, Describe(raw));
                return new BillingUnavailableException("The billing system could not process the request.", isTransient: false, (int)api.StatusCode, ex);

            case SdkTimeoutException timeout:
                _logger.LogWarning("Maxio {Operation} timed out after {Timeout}.", operation, timeout.Timeout);
                return new BillingUnavailableException("The billing system did not respond in time. Please retry shortly.", isTransient: true, innerException: ex);

            case SdkConnectionException:
                _logger.LogWarning(ex, "Maxio {Operation} could not connect.", operation);
                return new BillingUnavailableException("The billing system could not be reached. Please retry shortly.", isTransient: true, innerException: ex);

            case AuthSchemeException:
                _logger.LogError(ex.InnerException, "Maxio {Operation} has no usable credentials. Check Maxio:ApiKey.", operation);
                return new BillingUnavailableException("The billing system is not configured.", isTransient: false, innerException: ex);

            default:
                _logger.LogError(ex, "Maxio {Operation} failed.", operation);
                return new BillingUnavailableException("The billing system could not process the request.", isTransient: false, innerException: ex);
        }
    }

    private BillingUnavailableException Unreadable(string operation)
    {
        _logger.LogError("Maxio {Operation} returned a success without the expected record.", operation);
        return new BillingUnavailableException("The billing system returned a response that could not be processed.", isTransient: false);
    }

    private static bool IsClientError(HttpStatusCode status) => (int)status is >= 400 and < 500;

    private static int? StatusOf(Exception? ex) => ex is ApiException api ? (int)api.StatusCode : null;

    /// <summary>Provider error text for our logs only (bounded; may be HTML from a gateway). Never sent to callers.</summary>
    private static string Describe(RawError? raw)
    {
        if (raw is null)
        {
            return "(no body)";
        }

        try
        {
            var text = raw.ReadAsString();
            return text.Length <= 500 ? text : text[..500] + "…";
        }
        catch (Exception)
        {
            return "(unreadable body)";
        }
    }

    private static IReadOnlyList<string> ErrorMessages(MaxioAdvancedBilling.Models.AnyOf.Errors1? errors)
    {
        if (errors is null)
        {
            return Array.Empty<string>();
        }

        return errors.Match(
            onCustomerError: e => e.Customer is null ? Array.Empty<string>() : new[] { e.Customer },
            onListOfString: list => list,
            otherwise: (JsonElement raw) => new[] { raw.ToString() });
    }

    // ---- Mapping --------------------------------------------------------------------------------------------

    private static BillingCustomer? ToBillingCustomer(Customer? customer) =>
        customer?.Id is int id ? new BillingCustomer(id, customer.Reference) : null;

    internal static BillingSubscription? ToBillingSubscription(Subscription? subscription)
    {
        if (subscription?.Id is not int id)
        {
            return null;
        }

        var product = subscription.Product; // may be null (Maxio's newer catalog experience)
        return new BillingSubscription(
            id,
            subscription.Reference,
            subscription.Customer?.Id,
            subscription.State?.Value ?? "unknown",
            product?.Handle,
            product?.Name,
            subscription.ProductPriceInCents ?? product?.PriceInCents,
            subscription.Currency,
            product?.Interval,
            product?.IntervalUnit?.Value,
            // Next billing date: when Maxio will next attempt a charge; falls back to the period end.
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodEndsAt,
            subscription.ActivatedAt,
            subscription.CreatedAt);
    }
}
