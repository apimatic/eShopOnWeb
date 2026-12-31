using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as currently known by the billing provider.
/// </summary>
public record CustomerSubscription
{
    // States from which a subscription no longer bills and does not come back by itself. Everything else, including
    // past_due, unpaid and on_hold, still belongs to the shopper: selling the plan again would bill them twice.
    private static readonly HashSet<string> _endedStates = new(StringComparer.Ordinal)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public long Id { get; init; }

    /// <summary>Our own unique reference for the subscription; null when it was created outside of this application.</summary>
    public string? Reference { get; init; }

    /// <summary>Null when the subscription is not tied to a plan.</summary>
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }

    /// <summary>What this subscription is billed per period, which can differ from the plan's current list price.</summary>
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public required string State { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }

    /// <summary>When the provider will next assess the subscription, whether or not that leads to a charge.</summary>
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>The provider is still creating the subscription: its details are incomplete and creation can yet fail.</summary>
    public bool IsPending => State == "pending";

    public bool HasEnded => _endedStates.Contains(State);

    /// <summary>When the shopper will next be billed, or null if they will not be.</summary>
    public DateTimeOffset? NextBillingAt => HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt;
}
