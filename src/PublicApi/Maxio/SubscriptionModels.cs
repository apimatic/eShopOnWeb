using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed record PlanDto(string Handle, string? Name, string? Description, long? PriceInCents, decimal? Price, int? Interval, string? IntervalUnit);

public sealed record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);

public sealed record SubscriptionDto(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingDate);
