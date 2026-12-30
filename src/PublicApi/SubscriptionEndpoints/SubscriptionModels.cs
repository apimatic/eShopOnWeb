using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed record SubscriptionPlan(string ProductHandle, string Name, long PriceInCents,
    int Interval, string IntervalUnit);

public sealed record SubscriptionDetails(int Id, SubscriptionPlan Plan, string State,
    DateTimeOffset? NextBillingDate, string? Currency);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);

internal sealed class InvalidBillingResponseException : Exception;
internal sealed class BillingPendingException : Exception;
internal sealed record BillingCustomer(int Id);
