using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IMaxioBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);
    Task<SubscriptionDetails> SubscribeAsync(SubscribeCommand command, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
