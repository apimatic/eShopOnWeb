using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Idempotently enrolls the user in a plan. A repeated request for the same
    /// user + plan returns the existing subscription instead of creating another.
    /// </summary>
    Task<SubscriptionResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken);
}

public sealed record SubscriptionResult(SubscriptionDto Subscription, bool CreatedNow);
