using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription of the authenticated user, as recorded in Maxio.
/// </summary>
public class SubscriptionDto
{
    /// <summary>Maxio subscription id.</summary>
    public long Id { get; set; }

    /// <summary>Handle of the subscribed plan (Maxio product handle).</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Name of the subscribed plan.</summary>
    public string? PlanName { get; set; }

    /// <summary>
    /// Maxio subscription state, e.g. "active", "trialing", "past_due", "canceled", "expired".
    /// </summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Recurring amount of the subscription in cents.</summary>
    public long? PriceInCents { get; set; }

    public string? Currency { get; set; }

    /// <summary>
    /// When Maxio will next bill/renew this subscription (Maxio next_assessment_at). Moves to
    /// a retry time if a renewal payment fails.
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>True when cancellation has been scheduled for the end of the current period.</summary>
    public bool CancelAtEndOfPeriod { get; set; }

    public static SubscriptionDto FromModel(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        State = subscription.State,
        PriceInCents = subscription.PriceInCents,
        Currency = subscription.Currency,
        NextBillingDate = subscription.NextBillingDate,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        CreatedAt = subscription.CreatedAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod
    };
}