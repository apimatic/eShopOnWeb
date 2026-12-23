using System;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    /// <summary>Billing-system id of the subscription.</summary>
    public long Id { get; set; }

    /// <summary>Lifecycle state as reported by the billing system, for example <c>active</c>, <c>past_due</c> or <c>canceled</c>.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary><c>false</c> once the subscription has ended (canceled, expired, ...).</summary>
    public bool IsOngoing { get; set; }

    public long? PlanId { get; set; }

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>Recurring amount billed for this subscription, in minor units.</summary>
    public long? PriceInCents { get; set; }

    /// <summary><see cref="PriceInCents"/> expressed in major units.</summary>
    public decimal? Price { get; set; }

    public string? Currency { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    /// <summary>When the next charge will be attempted; <c>null</c> for a subscription that has ended.</summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }

    /// <summary>How payment is collected; <c>remittance</c> means the shopper is invoiced.</summary>
    public string? PaymentCollectionMethod { get; set; }

    public long? BalanceInCents { get; set; }

    public static SubscriptionDto From(Subscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        IsOngoing = subscription.IsOngoing,
        PlanId = subscription.PlanId,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        PriceInCents = subscription.PriceInCents,
        Price = subscription.PriceInCents is { } cents ? Money.FromCents(cents) : null,
        Currency = subscription.Currency,
        Interval = subscription.Interval,
        IntervalUnit = subscription.IntervalUnit,
        NextBillingAt = subscription.NextBillingAt,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        ActivatedAt = subscription.ActivatedAt,
        CreatedAt = subscription.CreatedAt,
        CanceledAt = subscription.CanceledAt,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod,
        BalanceInCents = subscription.BalanceInCents
    };
}
