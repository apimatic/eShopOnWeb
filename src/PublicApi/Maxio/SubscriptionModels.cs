using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string Handle, string Name, string? Description, long PriceInCents, decimal Price,
    int? Interval, string? IntervalUnit);

public record SubscriptionPlansResult(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string State, string PlanHandle, string PlanName, long PriceInCents,
    decimal Price, int? Interval, string? IntervalUnit, DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);

/// <summary>Identity of the authenticated caller, resolved from the JWT.</summary>
public record Caller(string Reference, string Email, string FirstName, string LastName);

/// <summary>A failure presented to the API caller with a caller-safe message.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
