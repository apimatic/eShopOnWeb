using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Dto;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Typed client for the subset of the Maxio Advanced Billing API used by eShopOnWeb.
/// Every method maps 1:1 to an operation in the Maxio OpenAPI specification:
///   - GET  /product_families/{product_family_id}/products.json   (product family id or "handle:" prefix)
///   - GET  /customers/lookup.json?reference=...                  (Read Customer by Reference)
///   - POST /customers.json                                       (Create Customer)
///   - GET  /customers/{customer_id}/subscriptions.json           (List Customer Subscriptions)
///   - POST /subscriptions.json                                   (Create Subscription)
/// </summary>
public interface IMaxioApiClient
{
    /// <summary>Lists the products (plans) of a product family. Accepts the family id or a "handle:{handle}" value.</summary>
    Task<IReadOnlyList<MaxioProduct>> ListFamilyProductsAsync(string familyIdOrHandle, CancellationToken cancellationToken = default);

    /// <summary>Reads a customer by their unique reference. Returns null when no customer matches (HTTP 404).</summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>Creates a customer. Throws <see cref="MaxioApiException"/> (e.g. 422) when the reference is already taken.</summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>Lists all subscriptions belonging to a customer.</summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>Creates a subscription for an existing customer and product.</summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken = default);
}