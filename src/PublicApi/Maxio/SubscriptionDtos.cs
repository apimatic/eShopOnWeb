using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record SubscriberIdentity(string UserId, string? Email);

public class PlanDto
{
    public string? Handle { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public long? PriceInCents { get; init; }
    public decimal? Price { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
}

public class SubscriptionDto
{
    public long Id { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long? PriceInCents { get; init; }
    public decimal? Price { get; init; }
    public string? State { get; init; }
    public bool IsActive { get; init; }
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
}

public record Listing<T>(IReadOnlyList<T> Items, bool Truncated);

public enum SubscriptionFailure { InvalidPlan, NotFound, Rejected, ProviderUnavailable, Throttled, Timeout, Incomplete }

/// <summary>A caller-safe failure; never carries provider or SDK text.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Kind { get; }
    public SubscriptionException(SubscriptionFailure kind, string message, Exception? inner = null) : base(message, inner) => Kind = kind;
}
