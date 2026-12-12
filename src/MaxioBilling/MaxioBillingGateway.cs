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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.MaxioBilling;

/// <summary>How a write to Maxio ended.</summary>
internal enum WriteStatus
{
    /// <summary>Maxio confirmed the write.</summary>
    Succeeded,

    /// <summary>Maxio refused the request (4xx): nothing was created and the caller can act on the errors.</summary>
    Rejected,

    /// <summary>
    /// Maxio did not process the request (our credentials, throttling, 408/425/503): nothing was created,
    /// but the shopper is not at fault either.
    /// </summary>
    NotApplied,

    /// <summary>The write may or may not have landed; it must be settled by re-reading Maxio.</summary>
    Unknown,
}

internal sealed record WriteResult<T>(
    WriteStatus Status,
    T? Value = default,
    int? ProviderStatusCode = null,
    IReadOnlyList<string>? Errors = null,
    Exception? Exception = null)
{
    public IReadOnlyList<string> ErrorMessages => Errors ?? Array.Empty<string>();
}

/// <summary>
/// The single place this application calls the Maxio Advanced Billing SDK. Every call goes through a
/// catch ladder that turns SDK failures into this application's billing exceptions (reads) or a
/// <see cref="WriteResult{T}"/> (writes), so SDK types never leak past this class.
/// </summary>
internal sealed class MaxioBillingGateway
{
    /// <summary>Maxio's maximum page size for product listings.</summary>
    internal const int ProductPageSize = 200;

    /// <summary>Backstop for the hand-written page walk: never more than this many pages per catalog read.</summary>
    internal const int MaxProductPages = 5;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    // Writes are never re-sent by the SDK: an application-level claim plus reconciliation owns them.
    private static RequestOptions NoRetry() => new() { MaxRetries = 0 };

    // ------------------------------------------------------------------ reads

    /// <summary>
    /// Lists the products of a product family (by handle), walking Maxio's pages with a hard cap.
    /// <c>Truncated</c> is true when the cap stopped the walk before Maxio signalled the last page.
    /// </summary>
    public async Task<(IReadOnlyList<Product> Products, bool Truncated)> ListFamilyProductsAsync(
        string productFamilyHandle, CancellationToken cancellationToken)
    {
        const string operation = "ListProductsForProductFamily";
        var products = new List<Product>();

        for (var page = 1; ; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{productFamilyHandle}",
                        Page = page,
                        PerPage = ProductPageSize,
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                var detail = ex.Error.Match<string?>(
                    onString: message => message,
                    otherwise: _ => null);
                if (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    // A configuration fault (wrong Maxio:ProductFamilyHandle or site), never the shopper's.
                    _logger.LogError("Maxio {Operation}: the configured product family was not found ({Detail}).", operation, detail);
                    throw new BillingUnavailableException("The subscription catalog is not available.", (int)ex.StatusCode, ex);
                }

                throw Unavailable(operation, ex);
            }
            catch (Exception ex) when (IsSdkFailure(ex))
            {
                throw Unavailable(operation, ex);
            }

            products.AddRange(items.Select(i => i.Product));

            if (items.Count < ProductPageSize)
            {
                return (products, false);
            }

            if (page >= MaxProductPages)
            {
                _logger.LogWarning("Maxio {Operation}: stopped after {Pages} pages; the plan catalog is truncated.", operation, page);
                return (products, true);
            }
        }
    }

    /// <summary>Looks a customer up by its unique reference. Returns null only on a 404.</summary>
    public async Task<int?> FindCustomerIdByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "ReadCustomerByReference";
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);

            return response.Customer.Id
                ?? throw new BillingUnavailableException("The billing system returned a customer without an id.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Only an explicit 404 means "no such customer". Any other failure is NOT an absence:
            // treating it as one would create a duplicate customer during an outage.
            return null;
        }
        catch (Exception ex) when (IsSdkFailure(ex))
        {
            throw Unavailable(operation, ex);
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        const string operation = "ListCustomerSubscriptions";
        try
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);

            return response
                .Select(r => r.Subscription)
                .Where(s => s is not null)
                .Select(s => s!)
                .ToList();
        }
        catch (Exception ex) when (IsSdkFailure(ex))
        {
            throw Unavailable(operation, ex);
        }
    }

    /// <summary>Looks a subscription up by the reference this application sent on create. Null only on a 404.</summary>
    public async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "FindSubscription";
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription;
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

            throw Unavailable(operation, ex);
        }
        catch (Exception ex) when (IsSdkFailure(ex))
        {
            throw Unavailable(operation, ex);
        }
    }

    public async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        const string operation = "ReadSubscription";
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken);
            return response.Subscription;
        }
        catch (Exception ex) when (IsSdkFailure(ex))
        {
            throw Unavailable(operation, ex);
        }
    }

    // ------------------------------------------------------------------ writes

    public async Task<WriteResult<int>> CreateCustomerAsync(
        string reference, string firstName, string lastName, string email, CancellationToken cancellationToken)
    {
        const string operation = "CreateCustomer";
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
                NoRetry(),
                cancellationToken);

            return response.Customer.Id is int id
                ? new WriteResult<int>(WriteStatus.Succeeded, id)
                : new WriteResult<int>(WriteStatus.Unknown, Errors: ["Maxio returned a customer without an id."]);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var errors = ex.Error.Match(
                onCustomerErrorResponse1: body => CustomerErrors(body.Errors),
                otherwise: _ => Array.Empty<string>());
            return ClassifyWriteError<int>(operation, ex, errors);
        }
        catch (Exception ex) when (IsSdkFailure(ex) || ex is OperationCanceledException)
        {
            return ClassifyWriteFailure<int>(operation, ex);
        }
    }

    public async Task<WriteResult<Subscription>> CreateSubscriptionAsync(
        int customerId, string productHandle, string reference, CancellationToken cancellationToken)
    {
        const string operation = "CreateSubscription";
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
                        },
                    },
                },
                NoRetry(),
                cancellationToken);

            return response.Subscription is { Id: not null } subscription
                ? new WriteResult<Subscription>(WriteStatus.Succeeded, subscription)
                : new WriteResult<Subscription>(WriteStatus.Unknown, Errors: ["Maxio returned no subscription in its response."]);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var errors = ex.Error.Match(
                onErrorListResponse1: body => body.Errors,
                otherwise: _ => Array.Empty<string>());
            return ClassifyWriteError<Subscription>(operation, ex, errors);
        }
        catch (Exception ex) when (IsSdkFailure(ex) || ex is OperationCanceledException)
        {
            return ClassifyWriteFailure<Subscription>(operation, ex);
        }
    }

    // ------------------------------------------------------------------ mapping

    internal static SubscriptionDetails? ToDetails(Subscription subscription)
    {
        if (subscription.Id is not int id)
        {
            return null;
        }

        var product = subscription.Product;
        return new SubscriptionDetails(
            SubscriptionId: id,
            State: subscription.State?.Value ?? "unknown",
            ProductHandle: product?.Handle,
            ProductName: product?.Name,
            PriceInCents: subscription.ProductPriceInCents ?? product?.PriceInCents,
            Currency: subscription.Currency,
            Interval: product?.Interval,
            IntervalUnit: product?.IntervalUnit?.Value,
            NextBillingAt: subscription.NextAssessmentAt,
            CurrentPeriodEndsAt: subscription.CurrentPeriodEndsAt,
            ActivatedAt: subscription.ActivatedAt,
            CreatedAt: subscription.CreatedAt);
    }

    /// <summary>
    /// States in which a subscription still counts as the shopper's enrollment in a plan. Anything the SDK
    /// does not know is treated as live, so the duplicate pre-check errs toward not creating a second one.
    /// </summary>
    private static readonly HashSet<string> EndedStates = new(StringComparer.Ordinal)
    {
        "canceled", "expired", "failed_to_create", "trial_ended",
    };

    internal static bool IsLive(Subscription subscription) =>
        subscription.State is not { } state || !EndedStates.Contains(state.Value);

    // ------------------------------------------------------------------ error translation

    private static bool IsSdkFailure(Exception ex) => ex is SdkException;

    private static IReadOnlyList<string> CustomerErrors(MaxioAdvancedBilling.Models.AnyOf.Errors1? errors) =>
        errors is null
            ? Array.Empty<string>()
            : errors.Match(
                onCustomerError: e => e.Customer is { } message ? new[] { message } : Array.Empty<string>(),
                onListOfString: list => list,
                otherwise: _ => Array.Empty<string>());

    private WriteResult<T> ClassifyWriteError<T>(string operation, ApiException ex, IReadOnlyList<string> errors)
    {
        var status = (int)ex.StatusCode;
        switch (status)
        {
            case 408 or 425 or 429 or 503:
                // The provider says it did not process the request.
                _logger.LogWarning("Maxio {Operation} was not processed: HTTP {Status}.", operation, status);
                return new WriteResult<T>(WriteStatus.NotApplied, ProviderStatusCode: status, Exception: ex);
            case 401 or 403:
                _logger.LogError("Maxio {Operation} refused our credentials: HTTP {Status}. Check Maxio:ApiKey / Maxio:Subdomain.", operation, status);
                return new WriteResult<T>(WriteStatus.NotApplied, ProviderStatusCode: status, Exception: ex);
            case >= 500:
                // A server error after the request was received: it may have acted.
                _logger.LogWarning("Maxio {Operation} answered HTTP {Status}; outcome unknown.", operation, status);
                return new WriteResult<T>(WriteStatus.Unknown, ProviderStatusCode: status, Exception: ex);
            default:
                _logger.LogWarning("Maxio {Operation} rejected the request: HTTP {Status}: {Errors}", operation, status, string.Join(" | ", errors));
                return new WriteResult<T>(WriteStatus.Rejected, ProviderStatusCode: status, Errors: errors, Exception: ex);
        }
    }

    private WriteResult<T> ClassifyWriteFailure<T>(string operation, Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde when (int)rde.StatusCode is >= 200 and < 300:
                // Maxio accepted the write but we cannot read the answer: the outcome is unknown, not failed.
                _logger.LogWarning(ex, "Maxio {Operation} succeeded with an unreadable body; outcome unknown.", operation);
                return new WriteResult<T>(WriteStatus.Unknown, ProviderStatusCode: (int)rde.StatusCode, Exception: ex);
            case ResponseDeserializationException rde:
                return ClassifyWriteError<T>(operation, rde, Array.Empty<string>());
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {Operation}: credentials are not configured.", operation);
                return new WriteResult<T>(WriteStatus.NotApplied, Exception: ex);
            case ApiException api:
                return ClassifyWriteError<T>(operation, api, Array.Empty<string>());
            default:
                // SdkConnectionException / SdkTimeoutException / cancellation: the bytes may have reached Maxio.
                _logger.LogWarning(ex, "Maxio {Operation}: no usable response ({Kind}); outcome unknown.", operation, ex.GetType().Name);
                return new WriteResult<T>(WriteStatus.Unknown, Exception: ex);
        }
    }

    private BillingUnavailableException Unavailable(string operation, Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Maxio {Operation} returned a body that could not be read (HTTP {Status}).", operation, (int)rde.StatusCode);
                return new BillingUnavailableException("The billing system returned a response that could not be processed.", (int)rde.StatusCode, ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                if (status is 401 or 403)
                {
                    _logger.LogError("Maxio {Operation} refused our credentials: HTTP {Status}. Check Maxio:ApiKey / Maxio:Subdomain.", operation, status);
                }
                else
                {
                    _logger.LogError("Maxio {Operation} failed: HTTP {Status}.", operation, status);
                }

                return new BillingUnavailableException("The billing system could not complete the request.", status, ex);
            case SdkTimeoutException timeout:
                _logger.LogError("Maxio {Operation} did not answer within {Timeout}.", operation, timeout.Timeout);
                return new BillingUnavailableException("The billing system did not answer in time.", null, ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio {Operation}: the billing system is unreachable.", operation);
                return new BillingUnavailableException("The billing system is unreachable.", null, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {Operation}: credentials are not configured.", operation);
                return new BillingUnavailableException("The billing system is not configured.", null, ex);
            default:
                _logger.LogError(ex, "Maxio {Operation} failed.", operation);
                return new BillingUnavailableException("The billing system could not complete the request.", null, ex);
        }
    }
}
