using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thin, typed wrapper over the Maxio Advanced Billing REST API endpoints used by the
/// eShopOnWeb subscription flow. All endpoints are verified against the official Maxio
/// developer portal (developers.maxio.com) and the Maxio sandbox API.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// Lists the (non-archived) products of a product family, addressed stably by handle:
    /// GET /product_families/handle:{handle}/products.json
    /// </summary>
    /// <exception cref="MaxioApiException">404 when the product family does not exist on the site.</exception>
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a single product by its handle: GET /products/handle/{handle}.json.
    /// Returns null when no product with that handle exists (Maxio 404).
    /// </summary>
    Task<MaxioProduct?> GetProductByHandleAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a customer by the application-side reference: GET /customers/lookup.json?reference={reference}.
    /// Returns null when no customer with that reference exists (Maxio 404).
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer: POST /customers.json. The reference must be unique — Maxio answers 422 otherwise.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(NewMaxioCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions of a customer: GET /customers/{customer_id}/subscriptions.json
    /// (this endpoint returns every subscription; it is not paginated).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription (enrolls the customer in a plan): POST /subscriptions.json.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(NewMaxioSubscription subscription, CancellationToken cancellationToken = default);
}