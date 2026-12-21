using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct = default);

    Task<SubscriptionCreationResult> SubscribeAsync(string userName, string email, string planHandle, CancellationToken ct = default);

    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct = default);
}

/// <summary>
/// <paramref name="Created"/> is false when an earlier subscribe request for the same
/// shopper and plan was re-read from Maxio instead of creating a second subscription.
/// </summary>
public sealed record SubscriptionCreationResult(SubscriptionDto Subscription, bool Created);
