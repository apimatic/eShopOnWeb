using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, string? firstName, string? lastName, CancellationToken ct);
    Task<MySubscriptionsResult> ListMySubscriptionsAsync(string userName, CancellationToken ct);
}
