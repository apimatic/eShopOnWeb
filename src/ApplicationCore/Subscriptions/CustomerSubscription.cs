using System;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A subscription held by a billing customer.
/// </summary>
public record CustomerSubscription
{
    // States from which a subscription does not come back on its own. Anything else (including
    // past_due, unpaid and on_hold) still counts as held, so it must not be duplicated.
    private static readonly string[] EndedStates = { "canceled", "expired", "failed_to_create", "trial_ended" };

    public required long Id { get; init; }
    public required long CustomerId { get; init; }
    public required string State { get; init; }
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public required long PriceInCents { get; init; }
    public required string Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? NextBillingAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    public bool IsEnded => IsEndedState(State);

    public static bool IsEndedState(string state) => EndedStates.Contains(state, StringComparer.OrdinalIgnoreCase);
}
