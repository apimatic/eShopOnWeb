using System;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A shopper's subscription, projected from a Maxio subscription: plan, price,
/// state and the billing dates that confirm the enrollment.
/// </summary>
public class SubscriptionDto
{
    /// <summary>The Maxio subscription id.</summary>
    public long Id { get; set; }

    /// <summary>The Maxio subscription state (e.g. active, trialing, past_due, canceled).</summary>
    public string? State { get; set; }

    /// <summary>The Maxio customer id the subscription belongs to.</summary>
    public long? CustomerId { get; set; }

    /// <summary>The stable Maxio handle of the subscribed plan, when the subscription has an associated product.</summary>
    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>The recurring plan price, in integer cents.</summary>
    public int? PriceInCents { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>The next billing (assessment) date.</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>Whether the subscription is scheduled to cancel at the end of the current period.</summary>
    public bool? CancelAtEndOfPeriod { get; set; }

    public static SubscriptionDto FromMaxio(MaxioSubscriptionInfo subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        CustomerId = subscription.CustomerId,
        PlanHandle = subscription.Plan?.Handle,
        PlanName = subscription.Plan?.Name,
        PriceInCents = subscription.Plan?.PriceInCents,
        Interval = subscription.Plan?.Interval,
        IntervalUnit = subscription.Plan?.IntervalUnit,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        ActivatedAt = subscription.ActivatedAt,
        CreatedAt = subscription.CreatedAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
    };
}