using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The shopper is identified by their eShop user id (email is only used when a Maxio customer is first created).</summary>
public record Shopper(string UserId, string Email);

public interface ISubscriptionService
{
    Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(Shopper shopper, CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(Shopper shopper, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(Shopper shopper, int subscriptionId, CancellationToken ct);
}
