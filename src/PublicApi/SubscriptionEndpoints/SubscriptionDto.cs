using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A shopper's subscription, projected from the Maxio Subscription model.
/// </summary>
public class SubscriptionDto
{
    /// <summary>Maxio subscription id.</summary>
    public long Id { get; set; }

    /// <summary>Current Maxio state, e.g. "active", "past_due", "canceled".</summary>
    public string? State { get; set; }

    public string? PreviousState { get; set; }

    /// <summary>Id of the subscribed plan (Maxio product id).</summary>
    public long? PlanId { get; set; }

    /// <summary>Stable handle of the subscribed plan (Maxio product handle).</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Display name of the subscribed plan.</summary>
    public string? PlanName { get; set; }

    /// <summary>Recurring price of the plan in cents.</summary>
    public int? PriceInCents { get; set; }

    /// <summary>Billing interval unit, e.g. "month".</summary>
    public string? IntervalUnit { get; set; }

    public DateTimeOffset? CurrentPeriodStart { get; set; }

    public DateTimeOffset? CurrentPeriodEnd { get; set; }

    /// <summary>
    /// Next billing date: the date the subscription will next be assessed.
    /// Maxio's next_assessment_at, falling back to current_period_ends_at when absent.
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    /// <summary>When the subscription expires, if it is set to expire.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }

    /// <summary>True when cancellation is scheduled for the end of the current paid period.</summary>
    public bool CancelAtEndOfPeriod { get; set; }

    public string? CancellationMessage { get; set; }

    public string? ReasonCode { get; set; }

    /// <summary>How payments are collected, e.g. "remittance" (invoiced) or "automatic" (card on file).</summary>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Outstanding balance on the subscription in cents (non-zero for remittance invoices awaiting payment).</summary>
    public int? BalanceInCents { get; set; }

    /// <summary>Maxio customer id backing this subscription.</summary>
    public long? CustomerId { get; set; }

    /// <summary>The eShopOnWeb user reference tied to this subscription's Maxio customer.</summary>
    public string? CustomerReference { get; set; }
}