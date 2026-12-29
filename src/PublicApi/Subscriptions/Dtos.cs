using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record PlanDto(string Handle, string Name, string? Description, decimal Price, string Currency, int? Interval, string? IntervalUnit);

public sealed record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);

public sealed record SubscriptionDto(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public sealed record SubscriptionListDto(IReadOnlyList<SubscriptionDto> Subscriptions, bool Truncated);
