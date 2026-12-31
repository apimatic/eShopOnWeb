using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A customer's subscription, as reported by the billing system of record.
/// </summary>
public record CustomerSubscription
{
    public long Id { get; init; }
    public long CustomerId { get; init; }
    public string? Reference { get; init; }
    public string State { get; init; } = string.Empty;
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public long BalanceInCents { get; init; }
    public string? PaymentCollectionMethod { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }

    /// <summary>
    /// False only for states that are over for good. Anything else - including problem states,
    /// paused/on-hold ones and states this code does not know yet - still occupies the plan, so
    /// that subscribing again never produces a second subscription next to it.
    /// </summary>
    public bool IsLive => State is not ("canceled" or "expired" or "failed_to_create" or "trial_ended");

    public DateTimeOffset? NextBillingAt => IsLive ? NextAssessmentAt ?? CurrentPeriodEndsAt : null;
}
