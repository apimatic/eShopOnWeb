using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Client for the Maxio Advanced Billing REST API, covering the capabilities the
/// eShopOnWeb subscription integration needs: catalog reads (plans/components),
/// idempotent customer management, and idempotent subscription management.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// Finds a customer by its unique application-side reference
    /// (GET /customers/lookup.json?reference=...). Returns null when no customer matches.
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer (POST /customers.json). Maxio rejects a customer whose reference
    /// is already taken, so callers should prefer <see cref="EnsureCustomerAsync"/>.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerDraft draft, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the customer with the given reference, creating it when absent. Safe against
    /// double-clicks and concurrent requests: the reference is unique in Maxio, and a
    /// create that loses a race re-reads the customer that won.
    /// </summary>
    Task<MaxioCustomer> EnsureCustomerAsync(MaxioCustomerDraft draft, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists every (non-paginated-truncated) product of a product family
    /// (GET /product_families/{id or handle:handle}/products.json).
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the components of a product family
    /// (GET /product_families/{id or handle:handle}/components.json).
    /// </summary>
    Task<IReadOnlyList<MaxioComponent>> ListComponentsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a subscription by its unique application-side reference
    /// (GET /subscriptions/lookup.json?reference=...). Returns null when none matches.
    /// </summary>
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription (POST /subscriptions.json) with a per-request uniqueness token
    /// so retries after ambiguous failures cannot double-charge.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionDraft draft, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the subscriptions of a customer (GET /customers/{customer_id}/subscriptions.json).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);
}