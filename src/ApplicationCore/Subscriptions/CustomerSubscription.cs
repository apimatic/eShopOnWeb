using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A subscription as recorded by the billing system.
/// </summary>
public record CustomerSubscription
{
    // End-of-life states after which a shopper may sign up for the same plan again.
    // Anything else, including states introduced later, is treated as still subscribed
    // so that an unknown state can never lead to double billing.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    public required long Id { get; init; }
    public required long CustomerId { get; init; }
    public required string State { get; init; }
    public required string PlanHandle { get; init; }
    public required string PlanName { get; init; }
    public string? Reference { get; init; }
    public long PriceInCents { get; init; }
    public required string Currency { get; init; }
    public int Interval { get; init; }
    public required string IntervalUnit { get; init; }
    public string? PaymentCollectionMethod { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    public bool IsLive => !EndedStates.Contains(State);

    /// <summary>Still being created, so dates are not yet set and the signup can still fail.</summary>
    public bool IsPending => string.Equals(State, "pending", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// When the shopper will next be billed, or null if no further billing is scheduled.
    /// </summary>
    public DateTimeOffset? NextBillingDate => IsLive && !CancelAtEndOfPeriod ? NextAssessmentAt : null;
}
