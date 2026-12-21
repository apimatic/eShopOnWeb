using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A Maxio subscription as exposed by the subscriptions endpoints. Confirms the
/// plan, price, state and next billing date back to the caller.
/// </summary>
public class SubscriptionDto
{
    /// <summary>The Maxio subscription id.</summary>
    public int Id { get; set; }

    /// <summary>The app-generated reference tying this subscription to the eShopOnWeb user + plan.</summary>
    public string? Reference { get; set; }

    /// <summary>
    /// The Maxio subscription state (active, trialing, past_due, canceled, ...),
    /// per the spec's Subscription-State schema.
    /// </summary>
    public string? State { get; set; }

    /// <summary>The API handle of the subscribed plan.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>The display name of the subscribed plan.</summary>
    public string? PlanName { get; set; }

    /// <summary>The subscription's recurring price, in integer cents.</summary>
    public int PriceInCents { get; set; }

    /// <summary>The subscription's recurring price as a decimal amount (cents / 100).</summary>
    public decimal Price { get; set; }

    /// <summary>Recurring interval count of the subscribed plan.</summary>
    public int Interval { get; set; }

    /// <summary>"month" or "day", per the Maxio Interval-Unit schema.</summary>
    public string? IntervalUnit { get; set; }

    public DateTimeOffset? CurrentPeriodStartsAt { get; set; }

    /// <summary>
    /// The next billing date: mapped from the Maxio subscription's
    /// current_period_ends_at (the spec's Subscription schema has no next_billing_at
    /// response field; current_period_ends_at is when the next cycle/assessment occurs).
    /// </summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }
}