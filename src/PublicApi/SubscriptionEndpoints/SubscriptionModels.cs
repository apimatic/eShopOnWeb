using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    [Required]
    public required string ProductHandle { get; init; }
}

public sealed record PlanDto(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);

public sealed record SubscriptionDto(int Id, PlanDto Plan, string State, DateTimeOffset? NextBillingDate, string? Currency);

public sealed class ListPlansResponse : BaseResponse
{
    public required IReadOnlyList<PlanDto> Plans { get; init; }
    public bool IsTruncated { get; init; }
}

public sealed class MySubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionDto> Subscriptions { get; init; }
}

public sealed class SubscribeResponse : BaseResponse
{
    public required SubscriptionDto Subscription { get; init; }
    public bool Created { get; init; }
}
