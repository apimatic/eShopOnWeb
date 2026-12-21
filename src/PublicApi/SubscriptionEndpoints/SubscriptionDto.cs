using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription as seen by the eShopOnWeb shopper, projected from the Maxio
/// subscription resource (components/schemas/Subscription.yaml in the spec).
/// </summary>
public class SubscriptionDto
{
    /// <summary>The Maxio subscription id.</summary>
    public int Id { get; set; }

    /// <summary>Current state (e.g. "active", "trialing", "past_due", "canceled").</summary>
    public string? State { get; set; }

    /// <summary>The Maxio product (plan) id, when the subscription has an associated product.</summary>
    public int? ProductId { get; set; }

    /// <summary>The plan's stable API handle.</summary>
    public string? ProductHandle { get; set; }

    /// <summary>The plan's display name.</summary>
    public string? ProductName { get; set; }

    /// <summary>Recurring price of the subscribed plan version, in integer cents.</summary>
    public long PriceInCents { get; set; }

    /// <summary>Numeric billing interval of the plan (e.g. 1).</summary>
    public int? Interval { get; set; }

    /// <summary>Billing interval unit ("month" or "day").</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>When the current billing period started.</summary>
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>When the current billing period ends.</summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>
    /// Next billing date: when payment capture will be (or was retried at). This
    /// usually tracks <see cref="CurrentPeriodEndsAt"/> but diverges when a renewal
    /// payment failed and must be retried.
    /// </summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    /// <summary>When the subscription began.</summary>
    public DateTimeOffset? ActivatedAt { get; set; }

    /// <summary>When the subscription was created in Maxio.</summary>
    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>When the subscription was canceled, if it was.</summary>
    public DateTimeOffset? CanceledAt { get; set; }

    /// <summary>When the subscription expires, if it ever does.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>The Maxio customer id backing this subscription.</summary>
    public int? CustomerId { get; set; }

    /// <summary>The eShopOnWeb customer reference (Maxio customer reference).</summary>
    public string? CustomerReference { get; set; }
}