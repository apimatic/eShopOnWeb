using System;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A customer's subscription as recorded by Maxio (billing system of record).
/// </summary>
public class SubscriptionDto
{
    /// <summary>Maxio subscription id.</summary>
    public long Id { get; set; }

    /// <summary>Maxio subscription state (e.g. "active", "past_due", "canceled", "on_hold").</summary>
    public string? State { get; set; }

    /// <summary>Handle of the subscribed plan (Maxio product handle).</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Name of the subscribed plan.</summary>
    public string? PlanName { get; set; }

    /// <summary>Recurring plan price in the smallest currency unit (cents).</summary>
    public int PriceInCents { get; set; }

    /// <summary>Billing interval magnitude (e.g. 1).</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit (e.g. "month").</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>Currency of the subscription (e.g. "USD").</summary>
    public string? Currency { get; set; }

    /// <summary>
    /// Date/time of the next billing event (UTC). Sourced from Maxio's
    /// next_assessment_at, falling back to current_period_ends_at.
    /// </summary>
    public DateTime? NextBillingAt { get; set; }

    /// <summary>Start of the current billing period (UTC).</summary>
    public DateTime? CurrentPeriodStartedAt { get; set; }

    /// <summary>End of the current billing period (UTC).</summary>
    public DateTime? CurrentPeriodEndsAt { get; set; }

    /// <summary>Creation timestamp (UTC).</summary>
    public DateTime? CreatedAt { get; set; }

    /// <summary>Activation timestamp (UTC).</summary>
    public DateTime? ActivatedAt { get; set; }

    /// <summary>Cancellation timestamp (UTC), when canceled.</summary>
    public DateTime? CanceledAt { get; set; }

    /// <summary>Whether cancellation is scheduled for the end of the current period.</summary>
    public bool CancelAtEndOfPeriod { get; set; }

    /// <summary>Outstanding balance in the smallest currency unit (cents).</summary>
    public int BalanceInCents { get; set; }

    /// <summary>How invoices are collected (e.g. "remittance" = manually collected).</summary>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Application-supplied reference for the subscription.</summary>
    public string? Reference { get; set; }

    public static SubscriptionDto FromMaxio(MaxioSubscription subscription)
    {
        var product = subscription.Product;
        return new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State,
            PlanHandle = product?.Handle,
            PlanName = product?.Name,
            PriceInCents = product?.PriceInCents ?? subscription.ProductPriceInCents,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit,
            Currency = subscription.Currency,
            NextBillingAt = ToUtc(subscription.NextAssessmentAt) ?? ToUtc(subscription.CurrentPeriodEndsAt),
            CurrentPeriodStartedAt = ToUtc(subscription.CurrentPeriodStartedAt),
            CurrentPeriodEndsAt = ToUtc(subscription.CurrentPeriodEndsAt),
            CreatedAt = ToUtc(subscription.CreatedAt),
            ActivatedAt = ToUtc(subscription.ActivatedAt),
            CanceledAt = ToUtc(subscription.CanceledAt),
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
            BalanceInCents = subscription.BalanceInCents,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            Reference = subscription.Reference
        };
    }

    private static DateTime? ToUtc(DateTimeOffset? value) => value?.UtcDateTime;
}