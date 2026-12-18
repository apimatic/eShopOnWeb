using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface IMaxioSubscriptionService
{
    Task<SubscriptionPlansResult> GetPlansAsync(System.Guid correlationId, CancellationToken cancellationToken);
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, System.Guid correlationId, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, System.Guid correlationId, CancellationToken cancellationToken);
}

public sealed record SubscriptionPlansResult(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);

public sealed record SubscribeResult(SubscriptionDto Subscription, bool AlreadySubscribed);
