using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A plan a shopper can subscribe to.</summary>
public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);

public record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A shopper's subscription as held in the billing system.</summary>
public record SubscriptionSummary(
    int Id,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string State,
    DateTimeOffset? NextBillingDate);

public record SubscriptionSummaryList(IReadOnlyList<SubscriptionSummary> Subscriptions, bool Truncated);

/// <summary>The identity of the eShopOnWeb user the billing operations act for.</summary>
public record SubscriptionCaller(string UserId, string Email, string UserName);

public enum SubscriptionFailure
{
    InvalidPlan,
    NotFound,
    Conflict,
    Rejected,
    Unavailable,
    Timeout
}

public class SubscriptionException : Exception
{
    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null) : base(message, inner)
    {
        Failure = failure;
    }

    public SubscriptionFailure Failure { get; }
}
