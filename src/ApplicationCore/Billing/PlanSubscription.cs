using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A customer's enrollment in a plan, as reported by the billing system.
/// </summary>
public record PlanSubscription
{
    public long Id { get; init; }

    /// <summary>The unique reference eShopOnWeb assigned to the subscription when creating it.</summary>
    public string? Reference { get; init; }

    public required string State { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>
    /// True once the subscription is over for good. Anything else (including past due, on hold, or a state this
    /// application does not know about) still occupies the plan, so subscribing again would double-bill.
    /// </summary>
    public bool HasEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    /// <summary>
    /// When the customer will next be billed. The billing system keeps reporting a date for ended and on-hold
    /// subscriptions even though nothing will be charged, so those yield null.
    /// </summary>
    public DateTimeOffset? NextBillingAt => HasEnded || State == "on_hold" ? null : NextAssessmentAt;
}
