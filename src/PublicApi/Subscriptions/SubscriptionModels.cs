using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscribeRequest : BaseRequest
{
    [Required]
    public string ProductHandle { get; init; } = "";
}

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);

public sealed record SubscriptionDetails(int Id, SubscriptionPlan Plan, string? Currency, string State,
    DateTimeOffset? NextBillingDate);

public sealed class PlansResponse : BaseResponse
{
    public List<SubscriptionPlan> Plans { get; } = new();
    public bool IsTruncated { get; set; }
}

public sealed class MySubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionDetails> Subscriptions { get; init; }
}

public sealed class SubscribeResponse(Guid correlationId) : BaseResponse(correlationId)
{
    public required SubscriptionDetails Subscription { get; init; }
}
