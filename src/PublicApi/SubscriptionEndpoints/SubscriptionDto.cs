using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A shopper's subscription, as tracked by the billing system of record (Maxio).
/// </summary>
public class SubscriptionDto
{
    public int Id { get; set; }

    public string? Reference { get; set; }

    /// <summary>
    /// Subscription state in the billing system, e.g. "active", "trialing",
    /// "past_due", "canceled", "expired".
    /// </summary>
    public string State { get; set; } = string.Empty;

    public int? PlanId { get; set; }

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>Recurring amount currently subscribed, in the smallest currency unit.</summary>
    public long PriceInCents { get; set; }

    /// <summary>Recurring amount as a decimal amount.</summary>
    public decimal Price { get; set; }

    /// <summary>
    /// The next billing date: when the next regularly scheduled charge will be
    /// attempted (end of the current recurring period).
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public bool? CancelAtEndOfPeriod { get; set; }

    public static SubscriptionDto FromSubscription(Subscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        State = subscription.State,
        PlanId = subscription.PlanId,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        PriceInCents = subscription.PriceInCents,
        Price = subscription.PriceInCents / 100m,
        NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CreatedAt = subscription.CreatedAt,
        ActivatedAt = subscription.ActivatedAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod
    };
}