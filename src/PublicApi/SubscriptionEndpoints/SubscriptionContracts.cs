using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeToPlanRequest
{
    public required string PlanHandle { get; init; }
}

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool IsTruncated);

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long PriceInCents,
    decimal Price,
    int Interval,
    string IntervalUnit);

public sealed record MySubscriptionsResponse(IReadOnlyList<MySubscriptionDto> Subscriptions);

public sealed record MySubscriptionDto(
    int? SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingDate);
