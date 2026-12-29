using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string Handle, string Name, string? Description, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit);

/// <summary>The offered plans. <see cref="IsComplete"/> is false when the catalog walk hit its page ceiling.</summary>
public record PlanList(IReadOnlyList<PlanDto> Plans, bool IsComplete);

public record SubscriptionDto(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    decimal Price,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool CancelAtEndOfPeriod);
