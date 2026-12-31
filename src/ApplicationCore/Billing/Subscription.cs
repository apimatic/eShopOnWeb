using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription as currently recorded by the billing system.
/// </summary>
public record Subscription
{
    // States after which a subscription never bills again, so the shopper may start a new one.
    // Everything else - including on_hold/suspended, which can resume, and any state we do not know -
    // counts as current, because wrongly treating it as ended would bill the shopper twice.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public required long Id { get; init; }

    /// <summary>The unique reference this application assigned; null for subscriptions created elsewhere.</summary>
    public string? Reference { get; init; }

    public required string State { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }

    /// <summary>Recurring price the subscriber actually pays, in whole currency units.</summary>
    public decimal Price { get; init; }

    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    public bool HasEnded => _endedStates.Contains(State);

    /// <summary>When the shopper will next be billed, or null when no further billing is scheduled.</summary>
    public DateTimeOffset? NextBillingDate => HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt;
}
