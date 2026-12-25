using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal interface IMaxioApiClient
{
    string ApiBaseUrl { get; }
    Task<IReadOnlyList<MaxioProductFamilyEnvelope>> ListProductFamiliesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioProductEnvelope>> ListProductsForFamilyAsync(int familyId, int page, int perPage, CancellationToken cancellationToken);
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken);
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioSubscriptionEnvelope>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
}
