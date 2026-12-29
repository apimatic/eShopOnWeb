using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>The eShopOnWeb user on whose behalf a subscription operation runs.</summary>
public sealed record Subscriber(string Reference, string Email, string? DisplayName);

public interface ISubscriptionService
{
    Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(Subscriber subscriber, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(Subscriber subscriber, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(Subscriber subscriber, int subscriptionId, CancellationToken ct);
}
