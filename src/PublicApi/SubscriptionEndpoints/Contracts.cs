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

public sealed record ShopperSubscription(int Id, SubscriptionPlan Plan, string? Currency, string State,
    DateTimeOffset? NextBillingDate);

public sealed record PlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public sealed record SubscriptionsResponse(IReadOnlyList<ShopperSubscription> Subscriptions);

internal sealed class BillingResponseException : Exception;
internal sealed class BillingPendingException : Exception;
internal sealed class PlanUnavailableException : Exception;
