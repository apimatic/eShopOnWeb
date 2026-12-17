using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscription;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanListResult> ListPlansAsync(Guid correlationId, CancellationToken cancellationToken);

    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, Guid correlationId, CancellationToken cancellationToken);

    Task<SubscriptionListResult> ListMySubscriptionsAsync(string userName, Guid correlationId, CancellationToken cancellationToken);
}
