using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A customer's subscription as recorded by the billing provider.
/// </summary>
public record CustomerSubscription
{
    public long Id { get; init; }
    public long CustomerId { get; init; }
    public string? Reference { get; init; }
    public string State { get; init; } = string.Empty;
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public string? PaymentCollectionMethod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    public decimal Price => PriceInCents / 100m;

    public bool HasEnded => SubscriptionStates.HasEnded(State);

    /// <summary>
    /// The next date the customer will be billed. Null once the subscription has ended: the
    /// provider keeps the old period dates on canceled subscriptions, but nothing will be charged.
    /// </summary>
    public DateTimeOffset? NextBillingDate => HasEnded ? null : NextAssessmentAt;
}
