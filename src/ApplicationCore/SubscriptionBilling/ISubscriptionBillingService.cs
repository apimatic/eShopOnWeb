using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscriptionEnrollmentResult> SubscribeAsync(
        string userName,
        string planHandle,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(
        string userName,
        CancellationToken cancellationToken = default);
}
