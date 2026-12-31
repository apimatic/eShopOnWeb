using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SubscribeRequest(string? ProductHandle);

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public sealed record SubscriptionDetails(int Id, SubscriptionPlan Plan, string? Currency, string State,
    DateTimeOffset? NextBillingDate);
public sealed record ListPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public sealed record SubscribeResponse(SubscriptionDetails Subscription);
public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);

internal sealed class BillingProblem(int status, string title) : Exception(title)
{
    public int Status { get; } = status;
    public static BillingProblem InvalidResponse() => new(502, "Billing returned incomplete or inconsistent data.");
}

internal sealed class BillingPending : Exception;
