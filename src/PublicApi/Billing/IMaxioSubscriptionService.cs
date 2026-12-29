using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface IMaxioSubscriptionService
{
    Task<PlanListResult> ListPlansAsync(CancellationToken ct);
    Task<SubscribeResult> SubscribeAsync(ClaimsPrincipal caller, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(ClaimsPrincipal caller, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(ClaimsPrincipal caller, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(ClaimsPrincipal caller, int subscriptionId, CancellationToken ct);
}
