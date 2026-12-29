using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal caller, string planHandle);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(ClaimsPrincipal caller, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal caller, int subscriptionId, string planHandle);
    Task<SubscriptionDto> CancelAsync(ClaimsPrincipal caller, int subscriptionId);
}
