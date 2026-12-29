using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The authenticated eShop user, as the billing system sees them.</summary>
public record SubscriptionCaller(string Reference, string Email, string? FirstName = null, string? LastName = null);

public record SubscriptionPlanDto(string Handle, string Name, decimal Price, long PriceInCents, int? Interval, string? IntervalUnit);

public record PlansResult(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);
