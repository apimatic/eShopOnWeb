using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription as confirmed back to the shopper: plan, price, state and next billing date.
/// </summary>
public class SubscriptionDto
{
    /// <summary>Maxio subscription id.</summary>
    public int SubscriptionId { get; set; }

    /// <summary>Our deterministic reference for the subscription (Maxio enforces uniqueness).</summary>
    public string? Reference { get; set; }

    /// <summary>Maxio subscription state (e.g. "active", "canceled", "expired").</summary>
    public string? State { get; set; }

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>Recurring price in minor units (e.g. cents).</summary>
    public int PriceInCents { get; set; }

    /// <summary>Recurring price as a decimal (e.g. 299.00).</summary>
    public decimal Price { get; set; }

    public int Interval { get; set; }

    public string? IntervalUnit { get; set; }

    /// <summary>Date/time of the next billing event (next assessment / period end).</summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CurrentPeriodStartsAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>How payment is collected ("remittance" = invoiced, no card on file).</summary>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Current outstanding balance in minor units (e.g. cents).</summary>
    public int BalanceInCents { get; set; }
}