using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// An active (or historical) subscription of a shopper to a plan, as modeled by the billing system.
/// </summary>
public class SubscriptionInfo
{
    /// <summary>Unique identifier of the subscription in the billing system.</summary>
    public long Id { get; set; }

    /// <summary>Current lifecycle state (e.g. "active", "canceled", "past_due").</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Identifier of the shopper's customer record in the billing system.</summary>
    public long CustomerId { get; set; }

    /// <summary>Identifier of the subscribed plan in the billing system.</summary>
    public long PlanId { get; set; }

    /// <summary>Stable handle of the subscribed plan, when known.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Display name of the subscribed plan, when known.</summary>
    public string? PlanName { get; set; }

    /// <summary>Recurring price of the subscription, in major currency units.</summary>
    public decimal? Price { get; set; }

    /// <summary>ISO 4217 currency code of the price.</summary>
    public string? CurrencyCode { get; set; }

    /// <summary>Billing interval unit (e.g. "months").</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>Date/time the subscription was created in the billing system.</summary>
    public DateTime? CreatedAt { get; set; }

    /// <summary>Date/time the next recurring charge is expected, when scheduled.</summary>
    public DateTime? NextBillingDate { get; set; }
}