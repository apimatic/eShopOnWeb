using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A Maxio subscription as surfaced to the eShopOnWeb caller.
/// </summary>
public class SubscriptionDto
{
    public int Id { get; set; }

    /// <summary>The app-derived deterministic reference of the subscription in Maxio.</summary>
    public string? Reference { get; set; }

    /// <summary>Raw Maxio subscription state wire value (e.g. "active", "pending", "canceled").</summary>
    public string? State { get; set; }

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    public long? PriceInCents { get; set; }

    /// <summary>
    /// When the next regularly scheduled charge occurs (Maxio's documented
    /// current_period_ends_at — the generated model declares no next_billing_at member).
    /// </summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }
}