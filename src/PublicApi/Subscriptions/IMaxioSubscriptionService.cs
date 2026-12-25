using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface IMaxioSubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanResponse>> GetPlansAsync(CancellationToken cancellationToken);
    Task<SubscriptionResponse> SubscribeAsync(ClaimsPrincipal principal, string productHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionResponse>> GetMySubscriptionsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken);
}
