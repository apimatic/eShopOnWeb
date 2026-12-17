using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlansResult(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);

public sealed record SubscribeResult(SubscriptionDto Subscription, bool Replayed);

public sealed record MySubscriptionsResult(IReadOnlyList<SubscriptionDto> Subscriptions, int? CustomerId);

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlansResult> ListPlansAsync(Guid correlationId, CancellationToken cancellationToken);

    Task<SubscribeResult> SubscribeAsync(
        string userName,
        string productHandle,
        Guid correlationId,
        CancellationToken cancellationToken);

    Task<MySubscriptionsResult> GetMySubscriptionsAsync(
        string userName,
        Guid correlationId,
        CancellationToken cancellationToken);
}
