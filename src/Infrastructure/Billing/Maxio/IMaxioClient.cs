using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Typed client for the Maxio Advanced Billing REST API. Every method maps 1:1 to an
/// operation in the Maxio OpenAPI specification (maxio-spec/maxio/openapi.yaml);
/// endpoints, parameters, payloads and response envelopes all come from that spec.
/// </summary>
public interface IMaxioClient
{
    /// <summary>
    /// GET /product_families/{product_family_id}/products.json — lists the products
    /// (plans) of a product family, addressed by its stable handle
    /// ("handle:{productFamilyHandle}").
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsForProductFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /products/handle/{api_handle}.json — reads a single product by its API
    /// handle. Returns null when no product with that handle exists (HTTP 404).
    /// </summary>
    Task<MaxioProduct?> GetProductByHandleAsync(string productHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /customers/lookup.json?reference={reference} — reads a customer by the
    /// app-provided unique reference. Returns null when not found (HTTP 404).
    /// </summary>
    Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /customers.json — creates a customer. Maxio enforces that only one customer
    /// can exist for a given reference value. Throws <see cref="MaxioApiException"/>
    /// (HTTP 422) when validation fails, including reference conflicts.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /subscriptions/lookup.json?reference={reference} — finds a subscription by
    /// its app-provided reference. Returns null when not found (HTTP 404).
    /// </summary>
    Task<MaxioSubscription?> GetSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /subscriptions.json — creates a subscription for an existing customer
    /// (identified by customer_reference) and product (identified by product_handle).
    /// Throws <see cref="MaxioApiException"/> on validation failures (HTTP 422), e.g.
    /// when the product requires a payment method that was not supplied.
    /// </summary>
    /// <param name="creditCardAttributes">
    /// Optional card details attached to the subscription at signup (spec:
    /// Create-Subscription.credit_card_attributes). Needed on sites that enforce a
    /// payment method on file when a balance is due at signup.
    /// </param>
    Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, string customerReference, string reference, MaxioCreditCardAttributes? creditCardAttributes = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /customers/{customer_id}/subscriptions.json — lists all subscriptions that
    /// belong to a customer.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default);
}