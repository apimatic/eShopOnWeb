using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string Handle, string Name, string? Description, decimal Price, long PriceInCents, int? Interval, string? IntervalUnit);

public record SubscriptionDto(
    int Id,
    string State,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record PlansResult(IReadOnlyList<PlanDto> Plans, bool IsComplete);

public record SubscriptionsResult(IReadOnlyList<SubscriptionDto> Subscriptions, bool IsComplete);

public record SubscribeResult(SubscriptionDto Subscription, bool Created);

/// <summary>A failure already translated to what the caller should see.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
