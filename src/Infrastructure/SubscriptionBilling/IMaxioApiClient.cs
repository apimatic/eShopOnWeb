using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.SubscriptionBilling;

internal interface IMaxioApiClient
{
    Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(
        string productFamilyHandle,
        CancellationToken cancellationToken);

    Task<MaxioProduct?> GetProductByHandleAsync(
        string productHandle,
        CancellationToken cancellationToken);

    Task<MaxioCustomer?> FindCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken);

    Task<MaxioCustomer> CreateCustomerAsync(
        MaxioCreateCustomerPayload payload,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        long customerId,
        CancellationToken cancellationToken);

    Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioCreateSubscriptionPayload payload,
        CancellationToken cancellationToken);
}
