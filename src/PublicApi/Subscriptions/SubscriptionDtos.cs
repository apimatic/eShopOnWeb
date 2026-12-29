using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record PlanDto(string Handle, string? Name, long? PriceInCents, decimal? Price, int? Interval, string? IntervalUnit);

public sealed record SubscriptionDto(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

/// <summary>Failure with a caller-safe message and the HTTP status the API should answer with.</summary>
public sealed class SubscriptionException : Exception
{
    public int StatusCode { get; }
    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner) => StatusCode = statusCode;
}
