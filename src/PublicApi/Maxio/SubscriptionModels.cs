using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanInfo(string Handle, string Name, string? Description, long PriceInCents, decimal Price,
    int? Interval, string? IntervalUnit);

/// <summary>Result of reading the plan list. Truncated is true when the page cap was hit before the end.</summary>
public record PlanList(IReadOnlyList<PlanInfo> Plans, bool Truncated);

public record SubscriptionInfo(long? Id, string? Reference, string? PlanHandle, string? PlanName, long? PriceInCents,
    decimal? Price, string? State, DateTimeOffset? NextBillingDate, DateTimeOffset? CurrentPeriodEndsAt);
