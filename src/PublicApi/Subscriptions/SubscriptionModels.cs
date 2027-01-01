using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record Shopper(string UserId, string Email, string FirstName, string LastName);

public sealed class PlanDto
{
    public string Handle { get; init; } = string.Empty;
    public string? Name { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
}

public sealed class PlansResult
{
    public IReadOnlyList<PlanDto> Plans { get; init; } = Array.Empty<PlanDto>();
    /// <summary>True when the page cap was reached before the plan list ended.</summary>
    public bool IsTruncated { get; init; }
}

public sealed class SubscriptionDto
{
    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public string? State { get; init; }
    public DateTimeOffset? NextBillingDate { get; init; }
}

public enum SubscriptionFailure { Invalid, NotOffered, NotFound, Conflict, Rejected, Unavailable, Timeout }

/// <summary>Caller-safe failure; the message never carries provider or SDK detail.</summary>
public sealed class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }
    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null) : base(message, inner)
        => Failure = failure;
}
