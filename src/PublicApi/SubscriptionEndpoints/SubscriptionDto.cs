using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription belonging to the caller, as recorded by the billing system.
/// </summary>
public class SubscriptionDto
{
    /// <summary>Billing-system subscription id.</summary>
    public long Id { get; set; }

    /// <summary>Subscription state, e.g. "active", "trialing", "canceled", "expired".</summary>
    public string? State { get; set; }

    /// <summary>Application-generated idempotency reference of the subscription.</summary>
    public string? Reference { get; set; }

    /// <summary>Handle of the subscribed plan.</summary>
    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>Recurring plan price in the smallest currency unit (cents).</summary>
    public int? PlanPriceInCents { get; set; }

    /// <summary>Recurring plan price as a decimal amount.</summary>
    public decimal? PlanPrice { get; set; }

    public int? PlanInterval { get; set; }

    public string? PlanIntervalUnit { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>
    /// The date the current billing period ends — i.e. when the subscription next
    /// bills/renews (<c>current_period_ends_at</c> in the billing system).
    /// </summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }

    public bool? CancelAtEndOfPeriod { get; set; }

    public string? PaymentCollectionMethod { get; set; }
}