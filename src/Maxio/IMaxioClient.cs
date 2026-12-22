using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Maxio.Models;

namespace Microsoft.eShopWeb.Maxio;

/// <summary>
/// Typed client for the Maxio (Advanced Billing) API endpoints used by the
/// eShopOnWeb subscription flow. Every operation maps 1:1 to an operation in the
/// Maxio OpenAPI specification (maxio-spec/), which is the authoritative contract:
///
///   GET    /customers/lookup.json?reference=...        (readCustomerByReference; 404 = not found)
///   POST   /customers.json                             (createCustomer)
///   GET    /products.json                              (listProducts, paginated)
///   GET    /customers/{customer_id}/subscriptions.json (listCustomerSubscriptions)
///   POST   /subscriptions.json                         (createSubscription)
///
/// Authentication is HTTP Basic with the API key as the username and "x" as the
/// password (spec: components.securitySchemes.BasicAuth).
/// </summary>
public interface IMaxioClient
{
    /// <summary>
    /// Looks up a customer by their unique app-provided reference
    /// (GET /customers/lookup.json). Returns null when no customer matches (HTTP 404).
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer (POST /customers.json). The reference must be unique per site;
    /// a duplicate reference is rejected by Maxio with HTTP 422.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(CreateMaxioCustomerRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all products on the site, page by page (GET /products.json).
    /// Plans are products belonging to the configured product family; filtering by
    /// family happens in <see cref="MaxioSubscriptionService"/> because the spec's
    /// product list endpoint offers no family filter.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to a customer
    /// (GET /customers/{customer_id}/subscriptions.json).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription for an existing customer and product
    /// (POST /subscriptions.json).
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(CreateMaxioSubscriptionRequest request, CancellationToken cancellationToken = default);
}