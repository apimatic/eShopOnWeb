using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Thin, typed adapter over the Maxio Advanced Billing API. Every operation here
/// maps one-to-one to an operation in maxio-spec/maxio/openapi.yaml.
/// </summary>
public interface IMaxioClient
{
    /// <summary>GET /product_families/{product_family_id}/products.json</summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken);

    /// <summary>GET /products/{product_id}/price_points.json</summary>
    Task<IReadOnlyList<MaxioPricePoint>> ListProductPricePointsAsync(int productId, CancellationToken cancellationToken);

    /// <summary>GET /customers/lookup.json</summary>
    Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    /// <summary>POST /customers.json</summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate request, CancellationToken cancellationToken);

    /// <summary>GET /subscriptions/lookup.json</summary>
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    /// <summary>POST /subscriptions.json</summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreate request, CancellationToken cancellationToken);

    /// <summary>GET /subscriptions.json?customer_id=...</summary>
    Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsForCustomerAsync(int customerId, CancellationToken cancellationToken);

    /// <summary>GET /subscriptions/{subscription_id}.json</summary>
    Task<MaxioSubscription?> GetSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken);
}
