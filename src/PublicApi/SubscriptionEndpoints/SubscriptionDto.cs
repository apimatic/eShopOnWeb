using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A customer's subscription as recorded by Maxio (the billing system of record).
/// </summary>
public class SubscriptionDto
{
    /// <summary>The Maxio subscription id.</summary>
    public long Id { get; set; }

    /// <summary>
    /// Subscription state — e.g. "pending", "trialing", "active", "past_due", "canceled", "expired".
    /// </summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Handle of the subscribed plan (Maxio product).</summary>
    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>Name of the subscribed plan.</summary>
    public string PlanName { get; set; } = string.Empty;

    /// <summary>The recurring price of the subscription, in whole currency units.</summary>
    public decimal Price { get; set; }

    /// <summary>Numerical billing interval of the plan.</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit: "day" or "month".</summary>
    public string? IntervalUnit { get; set; }

    public string? Currency { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>Next billing date — when the next regularly scheduled charge will occur.</summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>When payment capture will be tried or retried (may diverge from the next billing date after a failed renewal).</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? TrialStartedAt { get; set; }

    public DateTimeOffset? TrialEndedAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }
}