using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string Handle, string Name, string? Description, decimal Price, int? Interval, string? IntervalUnit);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string State,
    string PlanHandle,
    string PlanName,
    decimal Price,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record SubscribeResult(SubscriptionDto Subscription, bool Created);

/// <summary>A failure already translated to something safe to show a caller.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }
    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
