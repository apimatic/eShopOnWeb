using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanListResult> GetAvailablePlansAsync(string userName, Guid correlationId, CancellationToken cancellationToken = default);

    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, Guid correlationId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string userName, Guid correlationId, CancellationToken cancellationToken = default);
}
