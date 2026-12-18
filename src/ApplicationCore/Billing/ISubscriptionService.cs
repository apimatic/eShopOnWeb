using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);
    Task<SubscriptionEnrollmentResult> SubscribeAsync(string userId, string email, string userName, string planHandle, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken = default);
}
