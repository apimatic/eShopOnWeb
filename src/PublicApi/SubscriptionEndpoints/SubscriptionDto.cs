using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// One of the caller's subscriptions as Maxio (the billing system of record) reports it:
/// plan, price, state and next-billing-date.
/// </summary>
public class SubscriptionDto
{
    /// <summary>The deterministic app-supplied Maxio reference for this subscription.</summary>
    public string? Reference { get; set; }

    /// <summary>The Maxio subscription id.</summary>
    public int? SubscriptionId { get; set; }

    /// <summary>The provider's subscription state (e.g. "active", "past_due", "canceled").</summary>
    public string? State { get; set; }

    /// <summary>The plan (Maxio product) handle subscribed to.</summary>
    public string? ProductHandle { get; set; }

    public string? ProductName { get; set; }

    /// <summary>The plan's price in cents at subscription time.</summary>
    public long? ProductPriceInCents { get; set; }

    /// <summary>The amount currently billed for this subscription, in cents.</summary>
    public long? CurrentBillingAmountInCents { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>
    /// The next-billing-date confirmation: the wire's next_billing_at when the provider
    /// sends it, otherwise the end of the current billing period (the next renewal).
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }
}