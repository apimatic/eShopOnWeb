using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A subscription as the billing provider holds it.</summary>
public record ShopperSubscription
{
    public required int Id { get; init; }

    /// <summary>The provider's state, e.g. <c>active</c>. New values may appear; treat unknown ones as live.</summary>
    public required string State { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long? PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? NextBillingDate { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>True when the subscription is over, so that the shopper may subscribe to the plan again.</summary>
    public bool HasEnded => IsEndedState(State);

    /// <summary>
    /// True while the provider is still creating the subscription. The record can disappear again when,
    /// for example, the first charge is refused, so it must not be taken for an existing subscription.
    /// </summary>
    public bool IsBeingCreated => State == "pending";

    public static bool IsEndedState(string? state) =>
        state is "canceled" or "expired" or "failed_to_create" or "trial_ended";
}
