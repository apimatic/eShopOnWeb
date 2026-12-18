using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscriptionEnrollmentResult> SubscribeAsync(
        UserBillingProfile user,
        string planHandle,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(
        UserBillingProfile user,
        CancellationToken cancellationToken = default);
}
