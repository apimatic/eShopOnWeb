using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public sealed record SubscriptionDetails(int Id, SubscriptionPlan Plan, string State, DateTimeOffset? NextBillingDate, string? Currency);
public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);
public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);
public sealed record SubscribeResponse(SubscriptionDetails Subscription, bool Created);
