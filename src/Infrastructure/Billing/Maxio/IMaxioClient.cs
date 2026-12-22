using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Low-level client for the Maxio Advanced Billing API.
/// Every method maps 1:1 to an operation defined by the Maxio OpenAPI
/// specification (maxio-spec/), which is the authoritative contract:
///  - ListProductsAsync              -> GET  /products.json
///  - FindCustomerByReferenceAsync   -> GET  /customers/lookup.json
///  - CreateCustomerAsync            -> POST /customers.json
///  - ListCustomerSubscriptionsAsync -> GET  /customers/{customer_id}/subscriptions.json
///  - CreateSubscriptionAsync        -> POST /subscriptions.json
/// </summary>
public interface IMaxioClient
{
    /// <summary>
    /// Lists one page of products for the site (GET /products.json).
    /// Returns an empty list when the page is beyond the last product.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(int page, int perPage, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a customer by their unique reference (GET /customers/lookup.json).
    /// Returns null when no customer matches (the API responds 404).
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer (POST /customers.json). The reference value must be
    /// unique; a conflict surfaces as a <see cref="MaxioApiException"/> with a
    /// 422 status.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to a customer
    /// (GET /customers/{customer_id}/subscriptions.json).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription (POST /subscriptions.json). Responds 201 with the
    /// created subscription.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default);
}