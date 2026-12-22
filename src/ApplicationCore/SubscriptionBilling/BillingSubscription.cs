using System;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>
/// A recurring subscription as known by the billing system of record, vendor-neutral projection.
/// </summary>
public class BillingSubscription
{
    public long Id { get; init; }

    /// <summary>Current state, e.g. active, past_due, canceled, expired (billing-system terminology).</summary>
    public string State { get; init; } = string.Empty;

    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public int PriceInCents { get; init; }
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }

    /// <summary>The date the next billing cycle renews (end of the current period).</summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }

    /// <summary>When payment capture will be tried or retried.</summary>
    public DateTimeOffset? NextAssessmentAt { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public long? CustomerId { get; init; }
}