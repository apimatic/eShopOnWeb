using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's enrollment in a plan, as reported by the billing system.
/// </summary>
public record PlanSubscription
{
    // End-of-life states from which a subscription no longer bills. Everything else, including states we do not
    // know about, counts as current so that an unexpected state can never lead to a second, duplicate enrollment.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    // Not over, but billing is stopped until the subscription is resumed.
    private const string OnHoldState = "on_hold";

    public long Id { get; init; }
    public string? Reference { get; init; }

    /// <summary>Null for subscriptions that were set up in the billing system without a plan.</summary>
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }

    public decimal? Price { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public required string State { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }

    /// <summary>
    /// When the billing system will next assess the subscription. It keeps a value even after a subscription
    /// ends, so use <see cref="NextBillingDate"/> for anything shown to the shopper.
    /// </summary>
    public DateTimeOffset? NextAssessmentAt { get; init; }

    /// <summary>
    /// The billing system is still setting the subscription up. This passes within seconds, and the subscription
    /// may yet turn out not to have been created.
    /// </summary>
    public bool IsBeingCreated => string.Equals(State, "pending", StringComparison.OrdinalIgnoreCase);

    public bool HasEnded => EndedStates.Contains(State);

    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod || string.Equals(State, OnHoldState, StringComparison.OrdinalIgnoreCase)
            ? null
            : NextAssessmentAt;
}
