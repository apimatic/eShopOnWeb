using System;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public int Id { get; set; }

    /// <summary>The billing system's subscription state (e.g. <c>active</c>, <c>canceled</c>).</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>True while the subscription is in force (not canceled, expired or otherwise ended).</summary>
    public bool IsActive { get; set; }

    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public decimal? Price { get; set; }
    public long? PriceInCents { get; set; }
    public string? Currency { get; set; }

    /// <summary>When the subscription is next billed; null once it has ended.</summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }

    /// <summary>A plan change scheduled for the next renewal, if any.</summary>
    public string? PendingPlanHandle { get; set; }

    public static SubscriptionDto From(BillingSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        IsActive = subscription.IsActive,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        PriceInCents = subscription.PriceInCents,
        Price = subscription.PriceInCents is { } cents ? cents / 100m : null,
        Currency = subscription.Currency,
        NextBillingDate = subscription.NextBillingAt,
        CanceledAt = subscription.CanceledAt,
        PendingPlanHandle = subscription.PendingPlanHandle,
    };
}
