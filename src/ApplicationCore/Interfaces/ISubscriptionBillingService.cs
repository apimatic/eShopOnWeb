using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    Task<SubscriptionEnrollmentResult> SubscribeAsync(
        string userReference,
        string userEmail,
        string planHandle,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(
        string userReference,
        CancellationToken cancellationToken = default);
}
