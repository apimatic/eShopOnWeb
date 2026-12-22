using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A Maxio subscription as shown to the shopper: plan, price, state, and next billing date.
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>Maxio subscription state (active, trialing, past_due, canceled, ...).</summary>
    public string? State { get; set; }

    public long PlanId { get; set; }

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    public long PriceInCents { get; set; }

    public decimal Price { get; set; }

    public int Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndedAt { get; set; }

    /// <summary>When the next payment will be captured (Maxio next_assessment_at).</summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public bool CancelAtEndOfPeriod { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }
}