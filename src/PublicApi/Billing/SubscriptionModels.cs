using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    long PriceInCents,
    int Interval,
    string IntervalUnit);

public sealed record SubscribeRequest(string? PlanHandle);

public sealed record SubscriptionDetails(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingDate);
