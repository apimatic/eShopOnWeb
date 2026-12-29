using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string Handle, string Name, string? Description, decimal Price, int? Interval, string? IntervalUnit);

public record PlanCatalog(IReadOnlyList<PlanDto> Plans, bool IsComplete);

public record SubscriptionDto(
    int Id,
    string? PlanHandle,
    string? PlanName,
    decimal Price,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);

/// <summary>The authenticated caller; Reference is the JWT name claim and doubles as the Maxio customer reference.</summary>
public record Caller(string Reference, string Email);

/// <summary>A failure already mapped to an HTTP status with a caller-safe message.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }

    public SubscriptionException(int statusCode, string message, IReadOnlyList<string>? errors = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }
}
