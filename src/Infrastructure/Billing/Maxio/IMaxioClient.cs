using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Typed client for the Maxio Advanced Billing operations this application uses. Every member maps one-to-one
/// to an operation of the OpenAPI specification in <c>maxio-spec/</c> and is named after its
/// <c>operationId</c>; paths, parameters, payloads and error models all come from that document.
/// </summary>
/// <remarks>
/// Failures are reported as <see cref="MaxioApiException"/> (non-success status),
/// <see cref="MaxioUnreachableException"/> (no response) or <see cref="MaxioProtocolException"/> (payload does
/// not match the spec).
/// </remarks>
public interface IMaxioClient
{
    /// <summary><c>readSite</c> - <c>GET /site.json</c>.</summary>
    Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>listProductsForProductFamily</c> - <c>GET /product_families/{product_family_id}/products.json</c>, addressing
    /// the family by handle (<c>handle:{handle}</c>). Archived products are not requested.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsForProductFamilyAsync(string productFamilyHandle, int page, int perPage, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>readCustomerByReference</c> - <c>GET /customers/lookup.json?reference=</c>. Returns <c>null</c> when no
    /// customer has the reference.
    /// </summary>
    Task<MaxioCustomer?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary><c>createCustomer</c> - <c>POST /customers.json</c>.</summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default);

    /// <summary><c>listSubscriptions</c> - <c>GET /subscriptions.json</c>, filtered by <c>customer_id</c>.</summary>
    Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, int page, int perPage, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>findSubscription</c> - <c>GET /subscriptions/lookup.json?reference=</c>. Returns <c>null</c> when no
    /// subscription has the reference.
    /// </summary>
    Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary><c>createSubscription</c> - <c>POST /subscriptions.json</c>.</summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken = default);
}
