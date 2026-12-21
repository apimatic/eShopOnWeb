using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The set of Advanced Billing operations required by the subscription capability.
/// Keeping this boundary narrow makes the HTTP transport substitutable in tests.
/// </summary>
public interface IMaxioClient
{
    Task<IReadOnlyList<MaxioProduct>> ListSubscriptionPlansAsync(CancellationToken cancellationToken);

    Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioCustomer> CreateCustomerAsync(string reference, string? email, CancellationToken cancellationToken);

    Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference, CancellationToken cancellationToken);

    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
}
