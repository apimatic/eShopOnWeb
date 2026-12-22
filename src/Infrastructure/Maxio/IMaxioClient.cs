using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Low-level client for the Maxio Advanced Billing API, built against the OpenAPI
/// specification in <c>maxio-spec/maxio/openapi.yaml</c>. All endpoints, parameters,
/// schemas and the authentication scheme (HTTP Basic: username = API key, password =
/// <c>x</c>) come from that specification.
/// </summary>
public interface IMaxioClient
{
    /// <summary>
    /// <c>GET /customers/lookup.json?reference=…</c> — reads a customer by their unique
    /// reference. Returns <c>null</c> when no customer matches (spec: 404).
    /// </summary>
    Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>POST /customers.json</c> — creates a customer. The <c>reference</c> value must
    /// be unique per site; creating a second customer with the same reference fails.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>GET /products.json</c> — lists all products for the site, following pagination
    /// (<c>per_page</c> maximum is 200 per the spec).
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>GET /subscriptions/lookup.json?reference=…</c> — finds a subscription by its
    /// reference. Returns <c>null</c> when none matches (spec: 404).
    /// </summary>
    Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>GET /customers/{customer_id}/subscriptions.json</c> — lists all subscriptions
    /// belonging to a customer.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>POST /subscriptions.json</c> — creates a subscription for an existing customer
    /// on a product (plan).
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken = default);
}