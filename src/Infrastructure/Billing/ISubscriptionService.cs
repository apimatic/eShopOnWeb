using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionDto> SubscribeAsync(SubscriptionIdentity identity, string? planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(SubscriptionIdentity identity, CancellationToken cancellationToken);
}
