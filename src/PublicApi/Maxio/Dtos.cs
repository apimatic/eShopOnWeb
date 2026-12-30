using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string Handle, string Name, decimal Price, string Currency, int? Interval, string? IntervalUnit, bool RequiresPaymentMethod);

public record PlansResult(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);
