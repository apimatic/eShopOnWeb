using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest(string? PlanHandle);

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public sealed record SubscriptionDetails(long Id, SubscriptionPlan? Plan, long PriceInCents, string Currency,
    string State, DateTimeOffset? NextBillingDate);
