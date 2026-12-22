using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Low-level gateway over the Maxio Advanced Billing REST API, built strictly
/// against the OpenAPI specification in /maxio-spec. One method per spec
/// operation the storefront needs; pagination, retries and error translation
/// are handled here so callers deal in domain objects.
/// </summary>
public interface IMaxioGateway
{
    /// <summary>
    /// GET /products.json — lists products across all pages (spec-capped at
    /// per_page=200). The caller filters by product family.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /customers/lookup.json?reference=... — returns the customer with the
    /// given unique reference, or null when no customer matches (404).
    /// </summary>
    Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /customers.json — creates a customer. The reference must be unique
    /// per site; a violation surfaces as <see cref="MaxioApiException"/> (422).
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /subscriptions/lookup.json?reference=... — returns the subscription
    /// with the given reference, or null when none matches (404).
    /// </summary>
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /subscriptions.json?customer_id=... — lists the given customer's
    /// subscriptions across all pages.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /subscriptions.json — creates a subscription (spec: 201 Created).
    /// Validation problems surface as <see cref="MaxioApiException"/> (422).
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscription subscription, CancellationToken cancellationToken = default);
}