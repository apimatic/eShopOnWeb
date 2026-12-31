using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as recorded by the billing system.
/// </summary>
public record CustomerSubscription
{
    // States after which the billing system will never bill the subscription again without a new signup.
    // Anything else (including states we don't know about yet) counts as still held, so we never double-bill.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public required long Id { get; init; }
    public long? CustomerId { get; init; }
    public string? Reference { get; init; }
    public required string State { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public string? PaymentCollectionMethod { get; init; }

    public bool IsEnded => EndedStates.Contains(State);

    /// <summary>
    /// When the shopper will next be billed, or null if no further billing is scheduled.
    /// </summary>
    public DateTimeOffset? NextBillingDate =>
        IsEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;

    public bool IsForPlan(string planHandle) =>
        string.Equals(PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase);
}
