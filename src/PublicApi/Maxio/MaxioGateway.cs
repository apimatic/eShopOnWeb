using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface IMaxioGateway
{
    Task<IReadOnlyList<ProductFamilyResponse>> ListProductFamiliesAsync(CancellationToken ct);
    Task<(IReadOnlyList<ProductResponse> Items, bool Truncated)> ListProductsAsync(string familyHandle, CancellationToken ct);
    Task<(IReadOnlyList<ProductPricePoint> Items, bool Truncated)> ListPricePointsAsync(string productHandle, CancellationToken ct);
    Task<CustomerResponse?> FindCustomerAsync(string reference, CancellationToken ct);
    Task<CustomerResponse> CreateCustomerAsync(string reference, string email, CancellationToken ct);
    Task<SubscriptionResponse?> FindSubscriptionAsync(string reference, CancellationToken ct);
    Task<SubscriptionResponse> CreateSubscriptionAsync(string planHandle, string pricePointHandle, int customerId, string reference, CancellationToken ct);
    Task<SubscriptionResponse> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct);
}

/// <summary>
/// The only place SDK exceptions are translated. Every operation is guarded: a read failure
/// degrades to an error, and a write failure is classified so the caller can reconcile it.
/// </summary>
public sealed class MaxioGateway : IMaxioGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private static readonly RequestOptions NoWriteRetries = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ProductFamilyResponse>> ListProductFamiliesAsync(CancellationToken ct)
    {
        try
        {
            return await _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: ct);
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, "list product families", "Could not read Maxio product families.", ex.Error.ReadAsString());
        }
        catch (ResponseDeserializationException ex)
        {
            throw Translate(ex, "list product families", "Maxio returned an unreadable product family response.");
        }
        catch (SdkTimeoutException ex)
        {
            throw Translate(ex, "list product families", "Maxio did not answer while listing product families.");
        }
        catch (SdkConnectionException ex)
        {
            throw Translate(ex, "list product families", "Maxio is unreachable while listing product families.");
        }
        catch (AuthSchemeException ex)
        {
            throw Translate(ex, "list product families", "Maxio credentials are not configured.");
        }
    }

    public async Task<(IReadOnlyList<ProductResponse> Items, bool Truncated)> ListProductsAsync(string familyHandle, CancellationToken ct)
    {
        var products = new List<ProductResponse>();
        try
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + familyHandle,
                        Page = page,
                        PerPage = PageSize
                    },
                    cancellationToken: ct);

                products.AddRange(batch);
                if (batch.Count < PageSize)
                {
                    return (products, false);
                }
            }

            return (products, true);
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            var detail = ex.Error.Match(
                onString: _ => "Maxio rejected the product family handle.",
                otherwise: raw => $"Maxio returned HTTP {(int)raw.StatusCode}.");
            throw Translate(ex, "list products", detail);
        }
        catch (ResponseDeserializationException ex)
        {
            throw Translate(ex, "list products", "Maxio returned an unreadable product response.");
        }
        catch (SdkTimeoutException ex)
        {
            throw Translate(ex, "list products", "Maxio did not answer while listing plans.");
        }
        catch (SdkConnectionException ex)
        {
            throw Translate(ex, "list products", "Maxio is unreachable while listing plans.");
        }
        catch (AuthSchemeException ex)
        {
            throw Translate(ex, "list products", "Maxio credentials are not configured.");
        }
    }

    public async Task<(IReadOnlyList<ProductPricePoint> Items, bool Truncated)> ListPricePointsAsync(string productHandle, CancellationToken ct)
    {
        var points = new List<ProductPricePoint>();
        try
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var response = await _client.ProductPricePoints.ListProductPricePoints(
                    new ListProductPricePointsRequest
                    {
                        ProductId = ProductId.String("handle:" + productHandle),
                        Page = page,
                        PerPage = PageSize
                    },
                    cancellationToken: ct);

                points.AddRange(response.PricePoints);
                if (response.PricePoints.Count < PageSize)
                {
                    return (points, false);
                }
            }

            return (points, true);
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, "list price points", "Could not read Maxio price points.", ex.Error.ReadAsString());
        }
        catch (ResponseDeserializationException ex)
        {
            throw Translate(ex, "list price points", "Maxio returned an unreadable price point response.");
        }
        catch (SdkTimeoutException ex)
        {
            throw Translate(ex, "list price points", "Maxio did not answer while listing price points.");
        }
        catch (SdkConnectionException ex)
        {
            throw Translate(ex, "list price points", "Maxio is unreachable while listing price points.");
        }
        catch (AuthSchemeException ex)
        {
            throw Translate(ex, "list price points", "Maxio credentials are not configured.");
        }
    }

    public async Task<CustomerResponse?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, "find customer", "Could not look up the Maxio customer.", ex.Error.ReadAsString());
        }
        catch (ResponseDeserializationException ex)
        {
            throw Translate(ex, "find customer", "Maxio returned an unreadable customer response.");
        }
        catch (SdkTimeoutException ex)
        {
            throw Translate(ex, "find customer", "Maxio did not answer while looking up the customer.");
        }
        catch (SdkConnectionException ex)
        {
            throw Translate(ex, "find customer", "Maxio is unreachable while looking up the customer.");
        }
        catch (AuthSchemeException ex)
        {
            throw Translate(ex, "find customer", "Maxio credentials are not configured.");
        }
    }

    public async Task<CustomerResponse> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var localPart = email.Split('@')[0];
        var firstName = SplitName(localPart, 0);
        var lastName = SplitName(localPart, 1) ?? "eShopOnWeb";
        try
        {
            return await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = email,
                            Reference = reference
                        }
                    }
                },
                NoWriteRetries,
                ct);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var detail = ex.Error.Match(
                onCustomerErrorResponseModel: _ => "Maxio rejected the customer details.",
                otherwise: raw => $"Maxio returned HTTP {(int)raw.StatusCode}.");
            throw Translate(ex, "create customer", detail, outcomeUnknown: IsUnknown(ex.StatusCode));
        }
        catch (ResponseDeserializationException ex)
        {
            throw Translate(ex, "create customer", "Maxio returned an unreadable customer response.", statusCode: ex.StatusCode);
        }
        catch (SdkTimeoutException ex)
        {
            throw Translate(ex, "create customer", "Maxio did not answer while creating the customer.", outcomeUnknown: true);
        }
        catch (SdkConnectionException ex)
        {
            throw Translate(ex, "create customer", "Maxio is unreachable while creating the customer.", outcomeUnknown: true);
        }
        catch (AuthSchemeException ex)
        {
            throw Translate(ex, "create customer", "Maxio credentials are not configured.");
        }
    }

    public async Task<SubscriptionResponse?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            throw Translate(ex, "find subscription", "Could not look up the Maxio subscription.", statusCode: ex.StatusCode);
        }
        catch (ResponseDeserializationException ex)
        {
            throw Translate(ex, "find subscription", "Maxio returned an unreadable subscription response.");
        }
        catch (SdkTimeoutException ex)
        {
            throw Translate(ex, "find subscription", "Maxio did not answer while looking up the subscription.");
        }
        catch (SdkConnectionException ex)
        {
            throw Translate(ex, "find subscription", "Maxio is unreachable while looking up the subscription.");
        }
        catch (AuthSchemeException ex)
        {
            throw Translate(ex, "find subscription", "Maxio credentials are not configured.");
        }
    }

    public async Task<SubscriptionResponse> CreateSubscriptionAsync(
        string planHandle, string pricePointHandle, int customerId, string reference, CancellationToken ct)
    {
        try
        {
            return await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            ProductPricePointHandle = pricePointHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            // The seeded plans do not require card capture. Invoice the
                            // customer instead of attempting automatic collection without a
                            // payment profile on file.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                NoWriteRetries,
                ct);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var detail = ex.Error.Match(
                onErrorListResponseModel: error =>
                {
                    var providerErrors = string.Join("; ", error.Errors);
                    _logger.LogWarning("Maxio subscription rejection: {ProviderErrors}", Truncate(providerErrors));
                    return "Maxio rejected the subscription request.";
                },
                otherwise: raw => $"Maxio returned HTTP {(int)raw.StatusCode}.");
            throw Translate(ex, "create subscription", detail, statusCode: ex.StatusCode, outcomeUnknown: IsUnknown(ex.StatusCode));
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, "create subscription", "Could not create the Maxio subscription.", statusCode: ex.StatusCode, outcomeUnknown: IsUnknown(ex.StatusCode));
        }
        catch (ResponseDeserializationException ex)
        {
            throw Translate(ex, "create subscription", "Maxio returned an unreadable subscription response.", statusCode: ex.StatusCode);
        }
        catch (SdkTimeoutException ex)
        {
            throw Translate(ex, "create subscription", "Maxio did not answer while creating the subscription.", outcomeUnknown: true);
        }
        catch (SdkConnectionException ex)
        {
            throw Translate(ex, "create subscription", "Maxio is unreachable while creating the subscription.", outcomeUnknown: true);
        }
        catch (AuthSchemeException ex)
        {
            throw Translate(ex, "create subscription", "Maxio credentials are not configured.");
        }
    }

    public async Task<SubscriptionResponse> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            return await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, "read subscription", "Could not read the Maxio subscription.", ex.Error.ReadAsString());
        }
        catch (ResponseDeserializationException ex)
        {
            throw Translate(ex, "read subscription", "Maxio returned an unreadable subscription response.");
        }
        catch (SdkTimeoutException ex)
        {
            throw Translate(ex, "read subscription", "Maxio did not answer while reading the subscription.");
        }
        catch (SdkConnectionException ex)
        {
            throw Translate(ex, "read subscription", "Maxio is unreachable while reading the subscription.");
        }
        catch (AuthSchemeException ex)
        {
            throw Translate(ex, "read subscription", "Maxio credentials are not configured.");
        }
    }

    public async Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        try
        {
            return await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, "list subscriptions", "Could not read Maxio subscriptions.", ex.Error.ReadAsString());
        }
        catch (ResponseDeserializationException ex)
        {
            throw Translate(ex, "list subscriptions", "Maxio returned an unreadable subscription list.");
        }
        catch (SdkTimeoutException ex)
        {
            throw Translate(ex, "list subscriptions", "Maxio did not answer while listing subscriptions.");
        }
        catch (SdkConnectionException ex)
        {
            throw Translate(ex, "list subscriptions", "Maxio is unreachable while listing subscriptions.");
        }
        catch (AuthSchemeException ex)
        {
            throw Translate(ex, "list subscriptions", "Maxio credentials are not configured.");
        }
    }

    private static string? SplitName(string value, int index)
    {
        var parts = value.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > index ? parts[index] : null;
    }

    private static bool IsUnknown(HttpStatusCode? status) =>
        status is null || status >= HttpStatusCode.InternalServerError || status == HttpStatusCode.RequestTimeout;

    private MaxioServiceException Translate(
        Exception ex, string operation, string message, string? providerDetail = null,
        HttpStatusCode? statusCode = null, bool outcomeUnknown = false)
    {
        var effectiveStatus = statusCode ?? (ex as ApiException)?.StatusCode;
        if (!string.IsNullOrWhiteSpace(providerDetail))
        {
            _logger.LogWarning("Maxio {Operation} failed with HTTP {Status}: {Detail}", operation,
                effectiveStatus?.ToString() ?? "none", Truncate(providerDetail));
        }
        else
        {
            _logger.LogWarning(ex, "Maxio {Operation} failed with HTTP {Status}", operation,
                effectiveStatus?.ToString() ?? "none");
        }

        return new MaxioServiceException(message, effectiveStatus, ex, outcomeUnknown);
    }

    private static string Truncate(string value) => value.Length <= 256 ? value : value[..256];
}
