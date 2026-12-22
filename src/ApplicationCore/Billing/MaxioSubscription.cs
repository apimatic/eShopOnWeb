using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A Maxio subscription. Field names mirror the Maxio Advanced Billing API JSON contract.
/// </summary>
public class MaxioSubscription
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string? State { get; set; }
    public int? CustomerId { get; set; }
    public int? ProductId { get; set; }
    public MaxioProduct? Product { get; set; }
    public int? ProductPriceInCents { get; set; }
    public int? ProductPricePointId { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }

    /// <summary>True when the subscription is live in some form (not canceled/expired).</summary>
    public bool IsProvisioned =>
        !string.IsNullOrEmpty(State) &&
        !string.Equals(State, "canceled", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(State, "expired", StringComparison.OrdinalIgnoreCase);
}