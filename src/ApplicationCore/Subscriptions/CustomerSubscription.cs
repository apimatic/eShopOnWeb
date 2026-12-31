using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as recorded by the billing system of record.
/// </summary>
public record CustomerSubscription
{
    public long Id { get; init; }
    public required string State { get; init; }
    public string PlanHandle { get; init; } = string.Empty;
    public string PlanName { get; init; } = string.Empty;
    public long PriceInCents { get; init; }
    public string Currency { get; init; } = string.Empty;
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public string PaymentCollectionMethod { get; init; } = string.Empty;

    /// <summary>
    /// False once the subscription has reached an end state and the shopper may sign up again.
    /// On-hold and suspended subscriptions can be resumed, so they still count as ongoing.
    /// </summary>
    public bool IsOngoing => !SubscriptionStates.IsEnded(State);
}
