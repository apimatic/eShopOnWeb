using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription as reported by the billing system.
/// </summary>
public record CustomerSubscription
{
    // End-of-life states a shopper can sign up again from. Every other state, including problem states such as
    // past_due or on_hold, is a subscription that still exists and must not be duplicated.
    private static readonly HashSet<string> _endedStates =
        new(StringComparer.OrdinalIgnoreCase) { "canceled", "expired", "failed_to_create", "trial_ended" };

    public required long Id { get; init; }
    /// <summary>The idempotency reference the subscription was created with, if any.</summary>
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public required string State { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>
    /// The billing system is still creating the subscription: its billing dates are not known, and it can yet fail.
    /// </summary>
    public bool IsBeingCreated => string.Equals(State, "pending", StringComparison.OrdinalIgnoreCase);

    public bool HasEnded => _endedStates.Contains(State);

    /// <summary>
    /// When the shopper is billed next; null when no further billing will take place.
    /// </summary>
    /// <remarks>The billing system keeps reporting assessment dates for subscriptions that are not going to renew.</remarks>
    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}
