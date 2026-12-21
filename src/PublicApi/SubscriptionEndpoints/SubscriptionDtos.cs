using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long PriceInCents,
    decimal Price,
    int? Interval,
    string? IntervalUnit);

public sealed record SubscriptionDto(
    int Id,
    string Reference,
    string PlanHandle,
    string PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingAtUtc);
