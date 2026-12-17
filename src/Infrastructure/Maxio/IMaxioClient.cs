using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public interface IMaxioClient
{
    Task<IReadOnlyList<SubscriptionPlan>> GetProductsForFamilyAsync(CancellationToken cancellationToken = default);

    Task<int?> FindCustomerIdByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    Task<int> CreateCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsForCustomerAsync(
        int customerId,
        CancellationToken cancellationToken = default);

    Task<SubscriptionInfo> CreateSubscriptionAsync(
        int customerId,
        string productHandle,
        string reference,
        CancellationToken cancellationToken = default);
}
