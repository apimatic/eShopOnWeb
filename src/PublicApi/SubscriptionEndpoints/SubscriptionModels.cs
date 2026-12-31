using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    [Required]
    public string ProductHandle { get; init; } = "";
}

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);

public sealed record SubscriptionDetails(int Id, SubscriptionPlan Plan, string? Currency, string State,
    DateTimeOffset? NextBillingDate);

public sealed class SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public sealed class SubscribeResponse(Guid correlationId, SubscriptionDetails subscription) : BaseResponse(correlationId)
{
    public SubscriptionDetails Subscription { get; } = subscription;
}

public sealed class MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> subscriptions) : BaseResponse
{
    public IReadOnlyList<SubscriptionDetails> Subscriptions { get; } = subscriptions;
}
