using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// The one boundary that talks to Maxio Advanced Billing. Every SDK call goes
/// through <see cref="Guarded"/> and every provider failure becomes a
/// <see cref="MaxioProviderException"/> with a caller-safe message.
/// </summary>
public sealed class MaxioBillingService
{
    // POSTs are never replayed by the SDK: 408/425/429/503 are retried on every
    // method by default, and a claim protects caller-level retries separately.
    private static readonly RequestOptions NoWriteRetries = new() { MaxRetries = 0 };

    private const int PageSize = 200;
    private const int MaxPages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioBillingService> _logger;
    private readonly string _productFamilyId;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        MaxioSettings settings,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _logger = logger;
        _productFamilyId = $"handle:{settings.ProductFamilyHandle}";
    }

    /// <summary>
    /// Derives the legal plan set from the configured product family. The page
    /// cap is a backstop against a provider that never stops paging; a capped
    /// walk reports <see cref="SubscriptionPlansResult.IsPartial"/>.
    /// </summary>
    public async Task<SubscriptionPlansResult> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await Guarded("ListProductsForProductFamily", async token =>
            {
                var result = await _client.ProductFamilies.ListProductsForProductFamilyAsResult(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = _productFamilyId,
                        Page = page,
                        PerPage = PageSize
                    },
                    cancellationToken: token);

                if (result.TryGetResponse(out var response))
                {
                    return response;
                }

                if (result.TryGetError(out var error))
                {
                    var detail = error.Match(
                        onString: message => message,
                        otherwise: raw => $"HTTP {(int)result.StatusCode}");
                    _logger.LogWarning("Maxio plan list rejected: {Detail}", detail);
                    throw new MaxioProviderException(
                        "ListProductsForProductFamily",
                        "Subscription plans could not be loaded.",
                        MapStatus(result.StatusCode),
                        result.StatusCode);
                }

                throw new MaxioProviderException(
                    "ListProductsForProductFamily",
                    "Subscription plans could not be loaded.",
                    ProviderFailureKind.Unknown);
            }, cancellationToken);

            plans.AddRange(batch
                .Where(item => item.Product is not null && item.Product.RequireCreditCard != true)
                .Select(item => ToPlanDto(item.Product)));

            if (batch.Count < PageSize)
            {
                return new SubscriptionPlansResult { Plans = plans };
            }
        }

        _logger.LogWarning("Maxio plan list hit the {MaxPages} page cap", MaxPages);
        return new SubscriptionPlansResult { Plans = plans, IsPartial = true };
    }

    /// <summary>
    /// Returns the Maxio customer id for a reference, or null when the provider
    /// reports that the customer does not exist yet.
    /// </summary>
    public async Task<int?> TryFindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        return await Guarded("ReadCustomerByReference", async token =>
        {
            var result = await _client.Customers.ReadCustomerByReferenceAsResult(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token);

            if (result.TryGetResponse(out var response))
            {
                return response.Customer?.Id;
            }

            if (result.TryGetError(out var error))
            {
                if (result.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                _logger.LogWarning("Maxio customer lookup failed with HTTP {(int)Status}", (int)result.StatusCode);
                throw new MaxioProviderException(
                    "ReadCustomerByReference",
                    "The billing provider could not be reached.",
                    MapStatus(result.StatusCode),
                    result.StatusCode);
            }

            throw new MaxioProviderException(
                "ReadCustomerByReference",
                "The billing provider could not be reached.",
                ProviderFailureKind.Unknown);
        }, cancellationToken);
    }

    /// <summary>
    /// Ensures the customer exists. The application claim is taken before this
    /// method is called; an ambiguous create is settled by re-reading by the
    /// same deterministic reference.
    /// </summary>
    public async Task<int> EnsureCustomerAsync(
        string reference,
        string email,
        CancellationToken cancellationToken)
    {
        var existing = await TryFindCustomerAsync(reference, cancellationToken);
        if (existing.HasValue)
        {
            return existing.Value;
        }

        try
        {
            return await Guarded("CreateCustomer", async token =>
            {
                var result = await _client.Customers.CreateCustomerAsResult(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = CustomerName.FromEmail(email),
                                LastName = "Subscriber",
                                Email = email,
                                Reference = reference
                            }
                        }
                    },
                    requestOptions: NoWriteRetries,
                    cancellationToken: token);

                if (result.TryGetResponse(out var response) && response.Customer?.Id is { } id)
                {
                    return id;
                }

                if (result.TryGetError(out var error))
                {
                    var details = error.Match(
                        onCustomerErrorResponseModel: model => model.Errors?.ToString() ?? "validation failed",
                        otherwise: raw => $"HTTP {(int)result.StatusCode}");
                    _logger.LogWarning("Maxio customer create rejected: {Detail}", details);
                    throw new MaxioProviderException(
                        "CreateCustomer",
                        "The billing provider rejected the customer details.",
                        MapStatus(result.StatusCode),
                        result.StatusCode);
                }

                throw new MaxioProviderException(
                    "CreateCustomer",
                    "The billing provider returned an unreadable response.",
                    ProviderFailureKind.Unknown);
            }, cancellationToken);
        }
        catch (MaxioProviderException ex) when (ex.IsAmbiguousWrite)
        {
            // The create may have landed even though we did not get an answer.
            var reconciled = await TryFindCustomerAsync(reference, cancellationToken);
            if (reconciled.HasValue)
            {
                return reconciled.Value;
            }

            throw;
        }
    }

    /// <summary>Creates a subscription and confirms its state with a read-back.</summary>
    public async Task<SubscriptionDto> CreateSubscriptionAsync(
        int customerId,
        string planHandle,
        string reference,
        DateTimeOffset nextBillingAt,
        CancellationToken cancellationToken)
    {
        try
        {
            var id = await Guarded("CreateSubscription", async token =>
            {
                var result = await _client.Subscriptions.CreateSubscriptionAsResult(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                Reference = reference,
                                // The SDK documents that a future next_billing_at
                                // creates the subscription with no initial charge and
                                // no payment captured. That keeps this flow free of
                                // card collection and 3-DS while Maxio remains the
                                // system of record for the recurring charge.
                                NextBillingAt = nextBillingAt
                                // No payment profile, card or bank account is sent.
                            }
                        }
                    },
                    requestOptions: NoWriteRetries,
                    cancellationToken: token);

                if (result.TryGetResponse(out var response) && response.Subscription?.Id is { } createdId)
                {
                    return createdId;
                }

                if (result.TryGetError(out var error))
                {
                    var details = error.Match(
                        onErrorListResponseModel: model => string.Join("; ", model.Errors),
                        otherwise: raw => $"HTTP {(int)result.StatusCode}");
                    _logger.LogWarning("Maxio subscription create rejected: {Detail}", details);
                    throw new MaxioProviderException(
                        "CreateSubscription",
                        "The billing provider rejected the subscription request.",
                        MapStatus(result.StatusCode),
                        result.StatusCode);
                }

                throw new MaxioProviderException(
                    "CreateSubscription",
                    "The billing provider returned an unreadable response.",
                    ProviderFailureKind.Unknown);
            }, cancellationToken);

            return await ReadSubscriptionAsync(id, cancellationToken)
                ?? throw new MaxioProviderException(
                    "ReadSubscription",
                    "The subscription could not be confirmed.",
                    ProviderFailureKind.Unknown);
        }
        catch (MaxioProviderException ex) when (ex.IsAmbiguousWrite)
        {
            var found = await FindSubscriptionAsync(reference, cancellationToken);
            if (found is not null)
            {
                return found;
            }

            throw;
        }
        catch (MaxioProviderException ex)
            when (ex.Operation == "CreateSubscription" && ex.Kind == ProviderFailureKind.InvalidRequest)
        {
            // The provider enforces reference uniqueness even when our local
            // claim was lost by a restart. Adopt that subscription instead of
            // reporting a rejection the caller cannot fix.
            var found = await FindSubscriptionAsync(reference, cancellationToken);
            if (found is not null)
            {
                return found;
            }

            throw;
        }
    }

    /// <summary>Reconciles an ambiguous write by the deterministic subscription reference.</summary>
    public async Task<SubscriptionDto?> FindSubscriptionAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        return await Guarded("FindSubscription", async token =>
        {
            var result = await _client.Subscriptions.FindSubscriptionAsResult(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: token);

            if (result.TryGetResponse(out var response))
            {
                return response.Subscription is null ? null : ToSubscriptionDto(response.Subscription);
            }

            if (result.TryGetError(out var error))
            {
                return error.Match<SubscriptionDto?>(
                    onNoContent: _ => null,
                    otherwise: raw => throw new MaxioProviderException(
                        "FindSubscription",
                        "The billing provider could not be reached.",
                        MapStatus(result.StatusCode),
                        result.StatusCode));
            }

            throw new MaxioProviderException(
                "FindSubscription",
                "The billing provider could not be reached.",
                ProviderFailureKind.Unknown);
        }, cancellationToken);
    }

    /// <summary>Fresh provider state for a known subscription id.</summary>
    public async Task<SubscriptionDto?> ReadSubscriptionAsync(
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        return await Guarded("ReadSubscription", async token =>
        {
            var result = await _client.Subscriptions.ReadSubscriptionAsResult(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: token);

            if (result.TryGetResponse(out var response))
            {
                return response.Subscription is null ? null : ToSubscriptionDto(response.Subscription);
            }

            if (result.TryGetError(out _))
            {
                if (result.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                throw new MaxioProviderException(
                    "ReadSubscription",
                    "The billing provider could not be reached.",
                    MapStatus(result.StatusCode),
                    result.StatusCode);
            }

            throw new MaxioProviderException(
                "ReadSubscription",
                "The billing provider could not be reached.",
                ProviderFailureKind.Unknown);
        }, cancellationToken);
    }

    /// <summary>
    /// Lists only the caller's subscriptions, resolved through the deterministic
    /// customer reference so the result survives an app restart.
    /// </summary>
    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(
        string userKey,
        CancellationToken cancellationToken)
    {
        var customerId = await TryFindCustomerAsync(MaxioReferences.ForCustomer(userKey), cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        return await Guarded("ListCustomerSubscriptions", async token =>
        {
            var result = await _client.Customers.ListCustomerSubscriptionsAsResult(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                cancellationToken: token);

            if (result.TryGetResponse(out var response))
            {
                return response
                    .Where(item => item.Subscription is not null)
                    .Select(item => ToSubscriptionDto(item.Subscription!))
                    .ToList();
            }

            if (result.TryGetError(out _))
            {
                throw new MaxioProviderException(
                    "ListCustomerSubscriptions",
                    "Subscriptions could not be loaded.",
                    MapStatus(result.StatusCode),
                    result.StatusCode);
            }

            throw new MaxioProviderException(
                "ListCustomerSubscriptions",
                "Subscriptions could not be loaded.",
                ProviderFailureKind.Unknown);
        }, cancellationToken);
    }

    private async Task<T> Guarded<T>(
        string operation,
        Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken)
    {
        try
        {
            return await call(cancellationToken).ConfigureAwait(false);
        }
        catch (ResponseDeserializationException ex)
        {
            // An unreadable 2xx means the write outcome is unknown; an unreadable
            // error body still carries the provider's rejection status.
            var kind = ex.StatusCode is >= HttpStatusCode.OK and < HttpStatusCode.Ambiguous
                ? ProviderFailureKind.Unknown
                : ProviderFailureKind.ProviderError;
            _logger.LogError(ex, "Maxio {Operation} returned an unreadable body (HTTP {Status})", operation, (int)ex.StatusCode);
            throw new MaxioProviderException(
                operation,
                "The billing provider returned an unreadable response.",
                kind,
                ex.StatusCode,
                ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} timed out", operation);
            throw new MaxioProviderException(
                operation,
                "The billing provider did not answer in time.",
                ProviderFailureKind.Unavailable,
                null,
                ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} could not be sent", operation);
            throw new MaxioProviderException(
                operation,
                "The billing provider could not be reached.",
                ProviderFailureKind.Unknown,
                null,
                ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} has no usable credentials", operation);
            throw new MaxioProviderException(
                operation,
                "Billing is not configured correctly.",
                ProviderFailureKind.ProviderError,
                null,
                ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} failed unexpectedly", operation);
            throw new MaxioProviderException(
                operation,
                "The billing provider could not be used.",
                ProviderFailureKind.ProviderError,
                null,
                ex);
        }
        catch (OperationCanceledException)
        {
            throw new MaxioProviderException(
                operation,
                "The billing provider did not answer in time.",
                ProviderFailureKind.Unavailable);
        }
    }

    private static ProviderFailureKind MapStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.NotFound => ProviderFailureKind.NotFound,
        HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity =>
            ProviderFailureKind.InvalidRequest,
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests => ProviderFailureKind.Unavailable,
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ProviderFailureKind.ProviderError,
        _ when (int)status >= 500 => ProviderFailureKind.ProviderError,
        _ => ProviderFailureKind.Unknown
    };

    private static SubscriptionPlanDto ToPlanDto(Product product) => new()
    {
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? string.Empty,
        Price = (product.PriceInCents ?? 0) / 100m,
        Interval = product.Interval ?? 0,
        IntervalUnit = product.IntervalUnit?.ToString() ?? string.Empty,
        RequiresPaymentMethod = product.RequireCreditCard == true
    };

    private static SubscriptionDto ToSubscriptionDto(Subscription subscription) => new()
    {
        Id = subscription.Id ?? 0,
        Reference = subscription.Reference ?? string.Empty,
        PlanHandle = subscription.Product?.Handle ?? string.Empty,
        PlanName = subscription.Product?.Name ?? string.Empty,
        Price = (subscription.ProductPriceInCents ?? 0) / 100m,
        State = subscription.State?.ToString() ?? "unknown",
        NextBillingDate = subscription.CurrentPeriodEndsAt
    };
}
