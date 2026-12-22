using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A subscription in Maxio (Advanced Billing), projected from the Billing API
/// subscription representation.
/// </summary>
public class MaxioSubscription
{
    private static readonly HashSet<string> LiveStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active",
        "trialing",
        "pending",
        "assessing",
        "past_due"
    };

    public long Id { get; init; }

    /// <summary>Maxio subscription state (active, trialing, past_due, canceled, ...).</summary>
    public string State { get; init; } = string.Empty;

    /// <summary>Reference assigned by eShopOnWeb when the subscription was created.</summary>
    public string? Reference { get; init; }

    public string? PlanHandle { get; init; }

    public string? PlanName { get; init; }

    /// <summary>Recurring price of the subscribed plan, in cents.</summary>
    public long? PriceInCents { get; init; }

    public int? Interval { get; init; }

    public string? IntervalUnit { get; init; }

    /// <summary>
    /// Next billing date: when the next recurring charge is scheduled to be attempted
    /// (Maxio current_period_ends_at, falling back to next_assessment_at).
    /// </summary>
    public DateTimeOffset? NextBillingAt { get; init; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }

    public DateTimeOffset? ActivatedAt { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public long BalanceInCents { get; init; }

    /// <summary>True when the subscription is in a live state (not ended/problem-free canceled).</summary>
    public bool IsLive => LiveStates.Contains(State);
}