using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscriptionPlanDto(string Handle, string? Name, long? PriceInCents, decimal? Price, int? Interval, string? IntervalUnit);

public record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record MySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

/// <summary>A failure already translated to a caller-safe status and message.</summary>
public sealed class SubscriptionException : Exception
{
    public int Status { get; }
    public SubscriptionException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}
