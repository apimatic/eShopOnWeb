using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public interface IMaxioSubscriptionBillingService
{
    Task<PlanCatalogResult> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscriptionEnrollmentResult> SubscribeAsync(
        string userId,
        string email,
        string planHandle,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionInfo>> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken = default);
}
