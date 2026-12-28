using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record PlanDto(string Handle, string Name, long PriceInCents, int? Interval, string? IntervalUnit);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int SubscriptionId,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record ListSubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);

public class SubscribeRequestBody
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequestBody
{
    public string? PlanHandle { get; set; }
}

public record ErrorBody(int StatusCode, string Message, IReadOnlyList<string> Errors);

/// <summary>An outcome the endpoints translate into an HTTP status.</summary>
public class SubscriptionException : Exception
{
    public int Status { get; }
    public IReadOnlyList<string> Errors { get; }

    public SubscriptionException(int status, string message, IReadOnlyList<string>? errors = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Errors = errors ?? Array.Empty<string>();
    }
}
