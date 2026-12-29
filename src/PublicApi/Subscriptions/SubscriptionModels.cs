using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string Name, string? Description, decimal Price, int? Interval, string? IntervalUnit);

public class PlanCatalog
{
    public IReadOnlyList<PlanDto> Plans { get; init; } = Array.Empty<PlanDto>();

    /// <summary>False when the page cap was hit, i.e. the list may be missing plans.</summary>
    public bool IsComplete { get; init; } = true;
}

public record SubscriptionDto(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingDate);

public enum SubscriptionFailure
{
    PlanNotOffered,
    NotFound,
    Conflict,
    Rejected,
    Unavailable,
    Upstream,
    Unauthorized,
}

/// <summary>Caller-safe failure of a subscription operation; the endpoint maps <see cref="Kind"/> to an HTTP status.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Kind { get; }

    public SubscriptionException(SubscriptionFailure kind, string message, Exception? inner = null) : base(message, inner)
    {
        Kind = kind;
    }
}
