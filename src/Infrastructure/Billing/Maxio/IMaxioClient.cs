using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Client for the operations of the Maxio Advanced Billing API this application uses.
/// The contract is the OpenAPI document in <c>maxio-spec/maxio/openapi.yaml</c>; every
/// member names the <c>operationId</c> it implements.
/// </summary>
/// <exception cref="MaxioApiException">Maxio answered with a non-success status.</exception>
/// <exception cref="MaxioTransportException">Maxio could not be reached or its answer could not be read.</exception>
public interface IMaxioClient
{
    /// <summary>
    /// <c>listProductsForProductFamily</c> - GET /product_families/{product_family_id}/products.json
    /// </summary>
    /// <param name="productFamilyId">The family's id, or its handle prefixed with <c>handle:</c>.</param>
    /// <param name="page">1-based page number.</param>
    /// <param name="perPage">Page size; Maxio caps it at 200.</param>
    Task<IReadOnlyList<MaxioProductResponse>> ListProductsForProductFamilyAsync(string productFamilyId, int page, int perPage, CancellationToken cancellationToken = default);

    /// <summary><c>readSite</c> - GET /site.json</summary>
    Task<MaxioSiteResponse> ReadSiteAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>readCustomerByReference</c> - GET /customers/lookup.json?reference=
    /// </summary>
    /// <returns>The single exact match, or null when no customer has the reference (HTTP 404).</returns>
    Task<MaxioCustomerResponse?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary><c>createCustomer</c> - POST /customers.json</summary>
    Task<MaxioCustomerResponse> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default);

    /// <summary><c>listCustomerSubscriptions</c> - GET /customers/{customer_id}/subscriptions.json</summary>
    Task<IReadOnlyList<MaxioSubscriptionResponse>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>findSubscription</c> - GET /subscriptions/lookup.json?reference=
    /// </summary>
    /// <returns>The subscription, or null when none has the reference (HTTP 404).</returns>
    Task<MaxioSubscriptionResponse?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary><c>createSubscription</c> - POST /subscriptions.json</summary>
    Task<MaxioSubscriptionResponse> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default);
}
