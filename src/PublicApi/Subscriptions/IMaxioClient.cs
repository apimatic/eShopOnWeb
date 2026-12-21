using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Thin typed client over the endpoints documented in maxio-spec/maxio/openapi.yaml.
/// Only paths and fields present in that specification are used here.
/// </summary>
public interface IMaxioClient
{
    Task<MaxioProductFamily?> GetProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string familyIdOrHandle, CancellationToken cancellationToken);
    Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsForCustomerAsync(int customerId, CancellationToken cancellationToken);
    Task<MaxioSubscription?> GetSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken);
    Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioSubscription> CreateSubscriptionAsync(int productId, int customerId, string reference, CancellationToken cancellationToken);
}
