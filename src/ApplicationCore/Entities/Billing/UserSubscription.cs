using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// A recurring subscription held by an eShopOnWeb user in the billing system.
/// </summary>
public class UserSubscription
{
    public long Id { get; set; }

    /// <summary>
    /// Billing-system state, e.g. <c>active</c>, <c>trialing</c>, <c>past_due</c>,
    /// <c>canceled</c>, <c>expired</c>.
    /// </summary>
    public string State { get; set; } = string.Empty;

    public long CustomerId { get; set; }

    /// <summary>Billing-system reference for the subscription, if one was set.</summary>
    public string? Reference { get; set; }

    public long? ProductId { get; set; }

    public string? ProductHandle { get; set; }

    public string? ProductName { get; set; }

    /// <summary>Recurring amount currently subscribed, in integer cents.</summary>
    public long PriceInCents { get; set; }

    public int Interval { get; set; }

    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>
    /// How payment is collected for this subscription, e.g. <c>automatic</c> or
    /// <c>remittance</c> (invoiced, not auto-charged).
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = string.Empty;

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>
    /// When the next regularly scheduled charge attempt occurs
    /// (the billing system's current-period end timestamp).
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}