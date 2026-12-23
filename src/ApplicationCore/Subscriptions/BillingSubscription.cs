using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A subscription as reported by the billing system of record.
/// </summary>
/// <param name="Id">Billing system identifier of the subscription.</param>
/// <param name="State">Raw billing-system state (for example <c>active</c>, <c>trialing</c>, <c>canceled</c>).</param>
/// <param name="PlanHandle">Handle of the subscribed plan.</param>
/// <param name="PlanName">Display name of the subscribed plan.</param>
/// <param name="PriceInCents">Recurring price this subscription is actually billed at.</param>
/// <param name="Interval">Length of the billing period, expressed in <paramref name="IntervalUnit"/>.</param>
/// <param name="IntervalUnit">Unit of the billing period (<c>month</c> or <c>day</c>).</param>
/// <param name="Currency">ISO currency code the subscription is billed in.</param>
/// <param name="NextBillingAt">When the billing system will next assess (bill) the subscription.</param>
/// <param name="CurrentPeriodStartedAt">Start of the current billing period.</param>
/// <param name="CurrentPeriodEndsAt">End of the current billing period.</param>
/// <param name="ActivatedAt">When the subscription became active.</param>
/// <param name="CreatedAt">When the subscription was created.</param>
/// <param name="CanceledAt">When the subscription was canceled, if it was.</param>
public sealed record BillingSubscription(
    string Id,
    string State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string? Currency,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt)
{
    /// <summary>
    /// True unless the subscription has reached an end-of-life state. A live subscription still
    /// occupies its plan: subscribing again to the same plan returns it instead of creating another.
    /// </summary>
    public bool IsLive => SubscriptionStates.IsLive(State);
}
