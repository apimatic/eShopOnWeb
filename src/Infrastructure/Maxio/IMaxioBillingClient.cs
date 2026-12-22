using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Low-level client for the Maxio Advanced Billing REST API. Every method maps to an
/// operation defined in the Maxio OpenAPI specification (maxio-spec/maxio/openapi.yaml);
/// the specification is the authoritative contract for paths, parameters, schemas and
/// the Basic auth scheme (username = API key, password = "x").
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// GET /customers/lookup.json?reference=... — finds a customer by their unique
    /// merchant-provided reference. Returns null when no customer matches.
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Idempotently ensures a customer exists for the given reference: looks the customer
    /// up first and only calls POST /customers.json when none exists. A concurrent create
    /// that loses the uniqueness race on the reference is resolved by re-looking the
    /// customer up, so repeated calls never create duplicate customers.
    /// </summary>
    Task<MaxioCustomer> EnsureCustomerAsync(string reference, string email, string firstName, string lastName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /products.json — lists all products of the site, following pagination.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /products/{product_id}.json — reads a product. Returns null when not found.
    /// </summary>
    Task<MaxioProduct?> GetProductAsync(long productId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /products/handle/{api_handle}.json — reads a product by handle. Returns null when not found.
    /// </summary>
    Task<MaxioProduct?> GetProductByHandleAsync(string productHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /products/{product_id}/price_points.json — lists the price points of a product.
    /// </summary>
    Task<IReadOnlyList<MaxioPricePoint>> ListProductPricePointsAsync(long productId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /customers/{customer_id}/subscriptions.json — lists all subscriptions of a customer.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /subscriptions.json — creates a subscription.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionInput subscription, CancellationToken cancellationToken = default);
}