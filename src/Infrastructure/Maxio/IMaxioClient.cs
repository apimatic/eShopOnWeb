using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// The Maxio Advanced Billing operations this application uses, named after their operationId in maxio-spec.
/// All methods throw <see cref="MaxioApiException"/> on failure.
/// </summary>
public interface IMaxioClient
{
    Task<IReadOnlyList<MaxioProduct>> ListProductsForProductFamilyAsync(CancellationToken cancellationToken);

    Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken);

    /// <summary>Returns null when no customer has the reference.</summary>
    Task<MaxioCustomer?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken);

    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken);

    /// <summary>Returns null when no subscription has the reference.</summary>
    Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken);
}
