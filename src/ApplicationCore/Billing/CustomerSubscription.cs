using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// One of a shopper's subscriptions, as held by the billing system of record.
/// </summary>
/// <param name="Id">Billing-system subscription id.</param>
/// <param name="PlanHandle">Handle of the plan the subscription is on (null for a plan-less subscription).</param>
/// <param name="PlanName">Display name of that plan.</param>
/// <param name="PriceInCents">Recurring amount the subscription is billed, in cents.</param>
/// <param name="Currency">ISO currency code, when reported.</param>
/// <param name="Interval">Length of one billing period.</param>
/// <param name="IntervalUnit">Unit of the billing period.</param>
/// <param name="State">Billing-system lifecycle state (for example <c>active</c>, <c>canceled</c>).</param>
/// <param name="IsActive">True while the subscription is live (active or trialing).</param>
/// <param name="NextBillingAt">When the next charge is scheduled; null once the subscription has ended.</param>
/// <param name="CurrentPeriodEndsAt">End of the current billing period.</param>
/// <param name="CanceledAt">When the subscription was canceled, if it was.</param>
/// <param name="CreatedAt">When the subscription was created.</param>
public sealed record CustomerSubscription(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? CreatedAt);
