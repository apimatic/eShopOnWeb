using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(
    string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public sealed record ShopperSubscription(
    long Id, SubscriptionPlan Plan, string State, DateTimeOffset? NextBillingAt);

public sealed record SubscribeRequest(string? PlanHandle);
