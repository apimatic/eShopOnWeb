using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

public interface IMaxioClient
{
    Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(CancellationToken ct);
    Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct);
    Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken ct);
    Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct);
    Task<MaxioSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference, CancellationToken ct);
    Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(int customerId, CancellationToken ct);
}
