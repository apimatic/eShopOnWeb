using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thin adapter over the Maxio (Chargify) Advanced Billing API — the system of record
/// for recurring subscriptions. Every method maps 1:1 onto a documented Billing API
/// endpoint (HTTP Basic auth with the API key, JSON payloads, ".json" suffixed routes).
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// Lists the non-archived plans (products) of the configured product family.
    /// Billing API: GET /product_families/{handle:handle}/products.json
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductFamilyPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a customer by the app-side reference value.
    /// Billing API: GET /customers/lookup.json?reference={reference}
    /// </summary>
    /// <returns>The customer, or <c>null</c> when no customer exists for the reference.</returns>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer. The reference value must be unique per Maxio site.
    /// Billing API: POST /customers.json
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerDetails customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates an existing customer's contact details (name/email).
    /// Billing API: PUT /customers/{id}.json
    /// </summary>
    Task UpdateCustomerAsync(long customerId, MaxioCustomerDetails customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to a customer.
    /// Billing API: GET /customers/{customer_id}/subscriptions.json
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Signs an existing customer up to a product (plan) by handle. No payment
    /// information is sent: the subscription is created with the configured payment
    /// collection method (remittance/invoice-based by default), which the Billing API
    /// permits for paid products without a payment method on file.
    /// Billing API: POST /subscriptions.json
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, long customerId, CancellationToken cancellationToken = default);
}