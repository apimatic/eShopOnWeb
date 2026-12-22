using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's enrolment in a <see cref="SubscriptionPlan"/>, as held by the billing system of record.
/// </summary>
public class Subscription
{
    /// <summary>Billing-system id of the subscription.</summary>
    public long Id { get; init; }

    /// <summary>Optional caller-supplied reference for the subscription.</summary>
    public string? Reference { get; init; }

    /// <summary>
    /// Billing-system state, e.g. "active", "trialing", "past_due" or "canceled".
    /// </summary>
    public string State { get; init; } = string.Empty;

    /// <summary>Handle of the plan the shopper is subscribed to.</summary>
    public string PlanHandle { get; init; } = string.Empty;

    /// <summary>Name of the plan the shopper is subscribed to.</summary>
    public string PlanName { get; init; } = string.Empty;

    /// <summary>The recurring price actually charged, in the smallest currency unit (cents).</summary>
    public int PriceInCents { get; init; }

    /// <summary>The recurring price actually charged, in whole currency units.</summary>
    public decimal Price => PriceInCents / 100m;

    /// <summary>Currency of <see cref="PriceInCents"/>, as reported by the billing system.</summary>
    public string? Currency { get; init; }

    public int? Interval { get; init; }

    public string? IntervalUnit { get; init; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }

    /// <summary>End of the current billing period; the subscription renews/bills at this point.</summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }

    /// <summary>When the billing system will next assess a charge.</summary>
    public DateTimeOffset? NextAssessmentAt { get; init; }

    /// <summary>
    /// The date the subscription next bills. Prefers the billing system's own
    /// next-assessment date and falls back to the end of the current period.
    /// </summary>
    public DateTimeOffset? NextBillingDate => NextAssessmentAt ?? CurrentPeriodEndsAt;

    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>True when cancellation has been scheduled but the subscription is still running.</summary>
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>Reference of the billing-system customer that owns the subscription.</summary>
    public string? CustomerReference { get; init; }

    /// <summary>
    /// True when the subscription still represents an ongoing commitment.
    /// Canceled subscriptions are kept for history but are not treated as an existing enrolment.
    /// </summary>
    public bool IsActive => !string.Equals(State, "canceled", StringComparison.OrdinalIgnoreCase);
}