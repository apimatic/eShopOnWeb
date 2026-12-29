using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>The authenticated shopper a subscription operation acts for.</summary>
/// <param name="UserId">Stable Identity user id (never reused); keys the Maxio customer.</param>
/// <param name="Email">Shopper email, sent to Maxio as the customer's email.</param>
public sealed record Subscriber(string UserId, string Email);

public sealed record SubscriptionPlan(
    string Handle, string Name, string? Description, decimal Price, string Currency,
    int? Interval, string? IntervalUnit);

public sealed record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

public sealed record SubscriptionSummary(
    int Id, string? PlanHandle, string? PlanName, decimal? Price, string State,
    DateTimeOffset? NextBillingDate, DateTimeOffset? CanceledAt);

public sealed record SubscriptionList(IReadOnlyList<SubscriptionSummary> Subscriptions, bool Truncated);

/// <summary>A refusal the API edge maps to an HTTP status with a caller-safe message.</summary>
public sealed class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
