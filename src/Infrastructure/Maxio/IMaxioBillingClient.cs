using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Low-level client for the Maxio Advanced Billing endpoints used by eShopOnWeb. Every method
/// maps 1:1 to an operation in the authoritative OpenAPI spec (maxio-spec/maxio/openapi.yaml);
/// no endpoint, parameter, or field outside the spec is used.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// Spec: GET /product_families/{product_family_id}/products.json — "List Products for
    /// Product Family". The path parameter accepts the family handle in "handle:" form, so no
    /// id resolution is needed (handles are stable across Maxio re-seeds; numeric ids are not).
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Spec: GET /customers/lookup.json?reference={reference} — "Read Customer by Reference".
    /// Returns null when no customer carries the reference (404).
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Spec: POST /customers.json — "Create Customer". The reference must be unique per site;
    /// a duplicate reference is rejected by Maxio (422).
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Spec: GET /customers/{customer_id}/subscriptions.json — "List Customer Subscriptions".
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Spec: GET /subscriptions/lookup.json?reference={reference} — "Find Subscription".
    /// Returns null when no subscription carries the reference (404).
    /// </summary>
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Spec: POST /subscriptions.json — "Create Subscription". Identifies the plan by
    /// product_handle and the customer by customer_id. When <paramref name="reference"/> is
    /// provided it must be unique per site (422 on conflict).
    /// <paramref name="paymentCollectionMethod"/> selects the billing architecture for the
    /// subscription (spec's Collection-Method schema); null defers to the site default.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, int customerId, string? reference, string? paymentCollectionMethod, CancellationToken cancellationToken = default);

    /// <summary>
    /// Spec: GET /site.json — "Read Site". Used to determine the site's billing architecture,
    /// which constrains the valid payment collection methods at signup.
    /// </summary>
    Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken = default);
}