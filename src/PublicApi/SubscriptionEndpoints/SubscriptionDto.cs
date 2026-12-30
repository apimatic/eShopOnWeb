using System;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A shopper's subscription as reported by the billing system of record (Maxio).</summary>
public class SubscriptionDto
{
    public int Id { get; set; }

    /// <summary>The provider's state, e.g. <c>active</c> or <c>canceled</c>.</summary>
    public string? State { get; set; }

    /// <summary>True while the subscription has not ended (not canceled, expired, ...).</summary>
    public bool IsActive { get; set; }

    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }

    /// <summary>Recurring price in the smallest currency unit (cents).</summary>
    public long? PriceInCents { get; set; }

    /// <summary>Recurring price in currency units (<see cref="PriceInCents"/> / 100).</summary>
    public decimal? Price { get; set; }

    public string? Currency { get; set; }
    public int? BillingInterval { get; set; }
    public string? BillingIntervalUnit { get; set; }

    /// <summary>When the next regularly scheduled charge happens (end of the current period).</summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }

    /// <summary>A plan change scheduled for the next renewal, if any.</summary>
    public string? PendingPlanHandle { get; set; }

    public static SubscriptionDto From(BillingSubscription s) => new()
    {
        Id = s.Id,
        State = s.State,
        IsActive = s.State is not null && !SubscriptionBillingService.IsEnded(s.State),
        PlanHandle = s.PlanHandle,
        PlanName = s.PlanName,
        PriceInCents = s.PriceInCents,
        Price = s.PriceInCents / 100m,
        Currency = s.Currency,
        BillingInterval = s.Interval,
        BillingIntervalUnit = s.IntervalUnit,
        NextBillingAt = s.NextBillingAt,
        CreatedAt = s.CreatedAt,
        ActivatedAt = s.ActivatedAt,
        CanceledAt = s.CanceledAt,
        PendingPlanHandle = s.PendingPlanHandle,
    };
}
