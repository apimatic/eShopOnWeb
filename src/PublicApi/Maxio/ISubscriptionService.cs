using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlansResult> GetPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(SubscriptionCaller caller, string planHandle, Guid correlationId, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListAsync(SubscriptionCaller caller, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(SubscriptionCaller caller, int subscriptionId, string planHandle, Guid correlationId, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(SubscriptionCaller caller, int subscriptionId, Guid correlationId, CancellationToken ct);
}
