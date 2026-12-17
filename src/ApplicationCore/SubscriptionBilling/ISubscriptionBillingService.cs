using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlansResult> GetPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionSummary>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
