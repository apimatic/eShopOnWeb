using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string Name, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit);

public record SubscriptionDto(
    int Id,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    decimal Price,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

/// <summary>A list that tells the caller whether it was cut short (page cap or deadline).</summary>
public record PagedResult<T>(IReadOnlyList<T> Items, bool IsComplete, int? NextPage);
