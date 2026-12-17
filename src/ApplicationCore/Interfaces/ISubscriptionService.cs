using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<MaxioPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);
    Task<SubscribeResult> SubscribeAsync(SubscriptionUser user, string planHandle, CancellationToken cancellationToken = default);
    Task<CustomerSubscriptionsResult> GetMySubscriptionsAsync(SubscriptionUser user, CancellationToken cancellationToken = default);
}
