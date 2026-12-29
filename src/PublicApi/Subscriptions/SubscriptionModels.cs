using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string Name, long PriceInCents, int? Interval, string? IntervalUnit);

public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    bool IsActive,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

/// <summary>A subscription plus whether it already existed (a repeated subscribe/switch).</summary>
public record SubscriptionOutcome(SubscriptionDto Subscription, bool Existing);

/// <summary>A failure already translated to a caller-safe HTTP status and message.</summary>
public class SubscriptionFailureException : Exception
{
    public int StatusCode { get; }
    public IReadOnlyList<string> Details { get; }

    public SubscriptionFailureException(int statusCode, string message, IReadOnlyList<string>? details = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Details = details ?? Array.Empty<string>();
    }
}
