using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as recorded in the billing system of record.
/// </summary>
public class SubscriptionDetails
{
    /// <summary>
    /// Billing-system identifier of the subscription.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// Lifecycle state, e.g. "active", "trialing", "past_due", "canceled".
    /// </summary>
    public string State { get; set; } = string.Empty;

    /// <summary>
    /// Handle of the plan (billable product) this subscription belongs to.
    /// </summary>
    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>
    /// Recurring price actually charged for this subscription, in the smallest currency unit (cents).
    /// </summary>
    public long PriceInCents { get; set; }

    public int Interval { get; set; }

    public string? IntervalUnit { get; set; }

    /// <summary>
    /// When the next billing period ends (i.e. the next scheduled billing date), if known.
    /// </summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>
    /// Reference linking the subscription back to the eShopOnWeb user (billing-system customer reference).
    /// </summary>
    public string? CustomerReference { get; set; }
}