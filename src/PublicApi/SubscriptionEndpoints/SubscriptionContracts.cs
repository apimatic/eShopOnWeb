using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(
    string ProductHandle,
    string Name,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresCreditCard);

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool Truncated);

public sealed record CreateSubscriptionRequest
{
    public string ProductHandle { get; init; } = string.Empty;
}

public sealed record SubscriptionDto(
    int? SubscriptionId,
    string? ProductHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingDate);

public sealed record CreateSubscriptionResponse(
    bool Created,
    SubscriptionDto Subscription);
