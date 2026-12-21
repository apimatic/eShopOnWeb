using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling.Maxio;

/// <summary>
/// Typed Maxio Advanced Billing client. Every operation maps one-to-one to a path defined by
/// maxio-spec/maxio/openapi.yaml; no endpoint or field outside that contract is used.
/// </summary>
internal interface IMaxioClient
{
    /// <summary>GET /product_families/{product_family_id}/products.json (id accepts handle:).</summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string familyHandle, CancellationToken cancellationToken);

    /// <summary>GET /customers/lookup.json?reference=... (null on 404).</summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    /// <summary>POST /customers.json.</summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken);

    /// <summary>GET /subscriptions/lookup.json?reference=... (null on 404).</summary>
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    /// <summary>GET /customers/{customer_id}/subscriptions.json.</summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    /// <summary>POST /subscriptions.json.</summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken);
}
