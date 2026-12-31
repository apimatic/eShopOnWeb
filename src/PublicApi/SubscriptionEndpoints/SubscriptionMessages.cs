using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed class SubscribeResponse(SubscribeRequest request, ShopperSubscription subscription)
    : BaseResponse(request.CorrelationId())
{
    public ShopperSubscription Subscription { get; } = subscription;
}

public sealed class ListPlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public sealed class ListSubscriptionsResponse(IReadOnlyList<ShopperSubscription> subscriptions) : BaseResponse
{
    public IReadOnlyList<ShopperSubscription> Subscriptions { get; } = subscriptions;
}
