using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription to a plan, as tracked by the billing system of record (Maxio).
/// </summary>
public class Subscription
{
    public int Id { get; set; }

    /// <summary>Reference value set by eShopOnWeb when the subscription was created, when present.</summary>
    public string? Reference { get; set; }

    /// <summary>
    /// Maxio subscription state, e.g. "active", "trialing", "past_due", "canceled", "expired".
    /// </summary>
    public string State { get; set; } = string.Empty;

    /// <summary>The plan (Maxio product) subscribed to, when the subscription is product-based.</summary>
    public int? PlanId { get; set; }

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>Recurring amount currently subscribed, in the smallest currency unit.</summary>
    public long PriceInCents { get; set; }

    /// <summary>
    /// End of the current recurring period — i.e. when the next regularly scheduled
    /// charge will be attempted (the next billing date).
    /// </summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>
    /// When payment capture will be (or was) tried. Tracks <see cref="CurrentPeriodEndsAt"/>
    /// under normal operation; diverges when a renewal payment must be retried.
    /// </summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public bool? CancelAtEndOfPeriod { get; set; }
}