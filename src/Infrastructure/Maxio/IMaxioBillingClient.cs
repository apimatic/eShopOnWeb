using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Typed client for the subset of the Maxio (Chargify) Billing API used by eShopOnWeb.
/// All calls are made against the configured site with HTTP Basic authentication
/// (API key as username, "X" as password).
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>Reads a product family by its API handle (e.g. "handle:eshop-subscribe").</summary>
    Task<MaxioProductFamily> GetProductFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists all (non-archived) products/plans of a product family, following pagination.</summary>
    Task<IReadOnlyList<MaxioProduct>> GetFamilyProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a customer by the application-side reference
    /// (GET /customers/lookup.json?reference=...). Returns null when not found (404).
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>Creates a customer. The reference value must be unique per site.</summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default);

    /// <summary>Lists all subscriptions of a customer, following pagination.</summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription for an existing customer and product.
    /// Throws <see cref="MaxioApiException"/> with StatusCode 409 when the
    /// uniqueness token was already submitted within the duplicate-prevention window.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default);
}