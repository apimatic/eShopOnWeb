using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Maxio;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Client for the Maxio Advanced Billing API, built against the OpenAPI specification
/// in maxio-spec/. Each method maps to exactly one operation from the specification.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// GET /product_families/handle:{productFamilyHandle}/products.json —
    /// lists the products (plans) belonging to a product family, addressed by handle.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> GetProductFamilyProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /customers/lookup.json?reference={reference} —
    /// returns the customer with the given unique reference, or null when no customer matches.
    /// </summary>
    Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /customers.json — creates a customer. The reference value must be unique per site.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /customers/{customerId}/subscriptions.json — lists all subscriptions of a customer.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /subscriptions.json — creates a subscription for an existing customer and product.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default);
}