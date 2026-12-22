using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring subscription held by a shopper in the billing system of record
/// (Maxio Advanced Billing).
/// </summary>
public class SubscriptionInfo
{
    /// <summary>
    /// Billing-system identifier of the subscription.
    /// </summary>
    public long Id { get; init; }

    /// <summary>
    /// Lifecycle state, e.g. "active", "past_due", "canceled".
    /// </summary>
    public string State { get; init; } = string.Empty;

    public string? ProductHandle { get; init; }

    public string? ProductName { get; init; }

    /// <summary>
    /// Recurring price in the smallest currency unit (cents).
    /// </summary>
    public long PriceInCents { get; init; }

    /// <summary>
    /// Recurring price expressed in major currency units.
    /// </summary>
    public decimal Price => PriceInCents / 100m;

    /// <summary>
    /// Number of <see cref="IntervalUnit"/>s between billings.
    /// </summary>
    public int Interval { get; init; }

    public string? IntervalUnit { get; init; }

    /// <summary>
    /// Date/time of the next billing event (Maxio "next_assessment_at").
    /// </summary>
    public DateTime? NextBillingAt { get; init; }

    public DateTime? CurrentPeriodStartedAt { get; init; }

    public DateTime? CurrentPeriodEndsAt { get; init; }

    public DateTime? ActivatedAt { get; init; }

    public DateTime? CreatedAt { get; init; }

    public DateTime? CanceledAt { get; init; }

    /// <summary>
    /// How payments are collected, e.g. "remittance" (invoiced) or "automatic" (card on file).
    /// </summary>
    public string? PaymentCollectionMethod { get; init; }

    /// <summary>
    /// Billing-system identifier of the owning customer.
    /// </summary>
    public long CustomerId { get; init; }
}