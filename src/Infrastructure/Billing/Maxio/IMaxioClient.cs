using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Typed access to the Maxio Advanced Billing operations used by the subscription feature.
/// Every route, parameter and payload maps to a definition in maxio-spec/maxio/openapi.yaml.
/// </summary>
public interface IMaxioClient
{
    // GET /site.json (readSite)
    Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken);

    // GET /customers/lookup.json (readCustomerByReference)
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    // POST /customers.json (createCustomer)
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerAttributes attributes, CancellationToken cancellationToken);

    // GET /subscriptions/lookup.json (findSubscription)
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    // POST /subscriptions.json (createSubscription)
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionAttributes attributes, CancellationToken cancellationToken);

    // GET /customers/{customer_id}/subscriptions.json (listCustomerSubscriptions)
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    // GET /products.json (listProductsForProductFamily), paginated
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken);

    // GET /products/{product_id}/price_points.json (listProductPricePoints)
    Task<IReadOnlyList<MaxioPricePoint>> ListProductPricePointsAsync(string productHandle, CancellationToken cancellationToken);
}
