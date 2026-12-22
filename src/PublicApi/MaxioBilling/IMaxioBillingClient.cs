using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// Typed client for the subset of the Maxio Advanced Billing API used by eShopOnWeb
/// subscription billing. Every operation, path, parameter, request/response shape and
/// the authentication scheme implemented here come from the Maxio OpenAPI specification
/// bundled in the repository's <c>maxio-spec/</c> folder, which is the authoritative
/// contract for all Maxio interactions.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// Lists the products (plans) of a product family —
    /// <c>GET /product_families/{product_family_id}/products.json</c>.
    /// The family can be given by id or by handle in the <c>handle:</c> format, as
    /// permitted by the specification. Results are paginated (per_page=200, the
    /// specification maximum) until the family is exhausted.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a customer by their unique application-side reference —
    /// <c>GET /customers/lookup.json?reference=...</c>. Returns null when no customer
    /// carries the reference (Maxio answers 404; the specification documents the 200
    /// success shape, the 404 not-found behavior is per the official Maxio documentation).
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer — <c>POST /customers.json</c>. The specification guarantees
    /// that only one customer can exist for a given <c>reference</c> value; a duplicate
    /// reference is rejected by Maxio with 422.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(NewMaxioCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions of a customer —
    /// <c>GET /customers/{customer_id}/subscriptions.json</c>.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription for an existing customer and product —
    /// <c>POST /subscriptions.json</c>. The client sends
    /// <c>payment_collection_method: remittance</c> (invoice-based collection): eShopOnWeb's
    /// subscription flow never captures payment methods, and Maxio rejects signups that
    /// would charge an automatic-collection balance with no payment method on file (422).
    /// Remittance is a first-class value of the specification's Create-Subscription request
    /// and lets enrollment succeed without card capture.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(NewMaxioSubscription subscription, CancellationToken cancellationToken = default);
}