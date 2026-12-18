using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    Task<SubscribeResult> SubscribeAsync(
        SubscriptionUser user,
        string planHandle,
        string? idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<UserSubscriptionsResult> GetUserSubscriptionsAsync(
        SubscriptionUser user,
        CancellationToken cancellationToken = default);
}
