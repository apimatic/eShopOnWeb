using System.Collections.Generic;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface IMaxioSubscriptionService
{
    Task<PlanList> ListPlansAsync();
    Task<SubscriptionDto> SubscribeAsync(string? userName, string? planHandle);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string? userName);
    Task<SubscriptionDto> SwitchAsync(string? userName, int subscriptionId, string? planHandle);
    Task<SubscriptionDto> CancelAsync(string? userName, int subscriptionId);
}
