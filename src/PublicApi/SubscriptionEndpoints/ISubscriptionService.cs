using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionService
{
    Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal caller, string? planHandle, CancellationToken requestAborted);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(ClaimsPrincipal caller, CancellationToken requestAborted);
    Task<SubscriptionDto> SwitchPlanAsync(ClaimsPrincipal caller, int subscriptionId, string? planHandle, CancellationToken requestAborted);
    Task<SubscriptionDto> CancelAsync(ClaimsPrincipal caller, int subscriptionId, CancellationToken requestAborted);
}
