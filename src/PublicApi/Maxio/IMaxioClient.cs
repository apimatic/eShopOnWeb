using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Typed client for the operations used by this integration. Every route, query parameter
/// and payload derives from maxio-spec/maxio/openapi.yaml.
/// </summary>
public interface IMaxioClient
{
    Task<string?> ReadSiteCurrencyAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<MaxioProductFamily>> ListProductFamiliesAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(int productFamilyId, CancellationToken cancellationToken);

    Task<MaxioPricePoint?> ReadPricePointAsync(int productId, int pricePointId, CancellationToken cancellationToken);

    Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioCustomer> CreateCustomerAsync(CreateCustomerPayload customer, CancellationToken cancellationToken);

    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscriptionPayload subscription, CancellationToken cancellationToken);
}
