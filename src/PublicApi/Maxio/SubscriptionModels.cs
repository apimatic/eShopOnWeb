using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string Handle, string Name, long? PriceInCents, decimal? Price, int? Interval, string? IntervalUnit, string? Description);

public record PlanListResult(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record SubscriptionListResult(IReadOnlyList<SubscriptionDto> Subscriptions, bool Truncated);

/// <summary>Identity of the caller as taken from the JWT; Email only needed when a customer must be created.</summary>
public record Caller(string Reference, string? Email);
