using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Low-level client for the Maxio (Chargify) Advanced Billing API.
/// Models the operations eShopOnWeb needs; see the Billing API reference for endpoint semantics.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// Finds a customer by their unique reference (GET /customers/lookup.json).
    /// Returns null when no customer with that reference exists.
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer (POST /customers.json). The reference must be unique per site;
    /// a duplicate reference results in a <see cref="MaxioApiException"/> (422/409).
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerRequest customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the non-archived products (plans) of a product family, addressed by handle
    /// (GET /product_families/handle:{handle}/products.json).
    /// </summary>
    Task<IReadOnlyList<MaxioPlan>> ListPlansAsync(string productFamilyHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a subscription by its reference (GET /subscriptions/lookup.json).
    /// Returns null when no subscription with that reference exists.
    /// </summary>
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription for a customer and product (POST /subscriptions.json).
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionRequest subscription, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to a customer (GET /customers/{customer_id}/subscriptions.json).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);
}