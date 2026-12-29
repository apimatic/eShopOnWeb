using System;
using System.Net;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string Handle, string Name, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit);

public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

/// <summary>The authenticated caller, derived from the JWT.</summary>
public record CallerIdentity(string Key, string Email, string FirstName, string LastName);

/// <summary>A failure already translated to a caller-safe HTTP status.</summary>
public class SubscriptionException : Exception
{
    public HttpStatusCode Status { get; }

    public SubscriptionException(HttpStatusCode status, string message, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
    }
}
