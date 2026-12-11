using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscriptionPlanDto(
    string Handle, string Name, string? Description, long PriceInCents, decimal Price,
    int? Interval, string? IntervalUnit);

public record PlanListing(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int? SubscriptionId, string PlanHandle, string? PlanName, long? PriceInCents, decimal? Price,
    int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingDate);
