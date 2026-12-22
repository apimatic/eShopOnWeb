using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A shopper's enrolment in a plan, as held by the billing system of record.
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    public string? Reference { get; set; }

    /// <summary>Billing-system state, e.g. "active", "trialing", "past_due" or "canceled".</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Handle of the subscribed plan.</summary>
    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>Name of the subscribed plan.</summary>
    public string PlanName { get; set; } = string.Empty;

    /// <summary>The recurring price charged, in the smallest currency unit (cents).</summary>
    public int PriceInCents { get; set; }

    /// <summary>The recurring price charged, in whole currency units.</summary>
    public decimal Price { get; set; }

    /// <summary>Currency of the price, as reported by the billing system.</summary>
    public string? Currency { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>End of the current billing period.</summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>When the billing system will next assess a charge.</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    /// <summary>The date the subscription next bills.</summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>True when cancellation is scheduled but the subscription is still running.</summary>
    public bool CancelAtEndOfPeriod { get; set; }

    /// <summary>True when the subscription still represents an ongoing commitment.</summary>
    public bool IsActive { get; set; }

    /// <summary>Reference of the billing-system customer that owns the subscription.</summary>
    public string? CustomerReference { get; set; }
}