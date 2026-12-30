using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    [Required, MaxLength(255)]
    public string PlanHandle { get; init; } = "";
}

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents,
    int Interval, string IntervalUnit);

public sealed record SubscriptionDetails(int Id, SubscriptionPlan Plan, string? Currency,
    string State, DateTimeOffset? NextBillingDate);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);
