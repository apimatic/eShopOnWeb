using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);

public sealed record ShopperSubscription(int Id, SubscriptionPlan Plan, string State, DateTimeOffset? NextBillingDate,
    string? Currency);

public sealed class SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public sealed class MySubscriptionsResponse(IReadOnlyList<ShopperSubscription> subscriptions) : BaseResponse
{
    public IReadOnlyList<ShopperSubscription> Subscriptions { get; } = subscriptions;
}

public sealed class SubscribeResponse(Guid correlationId, ShopperSubscription subscription) : BaseResponse(correlationId)
{
    public ShopperSubscription Subscription { get; } = subscription;
}
