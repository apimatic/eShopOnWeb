using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public record SubscriberIdentity(string UserName, string? Email);

public record SubscriptionPlan(string Handle, string Name, string? Description, long PriceInCents, decimal Price,
    int? Interval, string? IntervalUnit);

public record PlanListing(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

public record SubscriptionInfo(int SubscriptionId, string? PlanHandle, string? PlanName, long? PriceInCents,
    decimal? Price, string State, DateTimeOffset? NextBillingDate, DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public enum SubscriptionFailure
{
    InvalidRequest,   // 400
    NotFound,         // 404
    Rejected,         // 422: billing system refused the request
    Upstream,         // 502
    Timeout           // 504
}

/// <summary>Caller-safe failure of a subscription operation.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }

    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }
}
