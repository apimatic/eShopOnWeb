using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription enrollment as held by Maxio Advanced Billing (the billing system of
/// record), projected for the storefront.
/// </summary>
public class SubscriptionDto
{
    /// <summary>Maxio subscription id.</summary>
    public long Id { get; set; }

    /// <summary>Reference value assigned by eShopOnWeb when the subscription was created.</summary>
    public string? Reference { get; set; }

    /// <summary>Maxio subscription state, e.g. <c>active</c>, <c>trialing</c>, <c>past_due</c>, <c>canceled</c>.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Handle of the subscribed plan (Maxio product).</summary>
    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>Recurring price in cents.</summary>
    public int PriceInCents { get; set; }

    public int Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public DateTime? ActivatedAt { get; set; }

    public DateTime? CurrentPeriodStartedAt { get; set; }

    /// <summary>
    /// Next billing date: when the next regularly scheduled charge will occur.
    /// Mapped from the Maxio <c>current_period_ends_at</c> field.
    /// </summary>
    public DateTime? NextBillingAt { get; set; }

    public DateTime? CreatedAt { get; set; }

    public DateTime? ExpiresAt { get; set; }

    public DateTime? CanceledAt { get; set; }
}