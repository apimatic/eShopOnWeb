using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string Handle, string Name, decimal Price, int? Interval, string? IntervalUnit);

public record SubscriptionDto(
    int SubscriptionId,
    string State,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);

/// <summary>A failure already translated to what the caller should see.</summary>
public class SubscriptionException : Exception
{
    public HttpStatusCode Status { get; }

    public SubscriptionException(HttpStatusCode status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}
