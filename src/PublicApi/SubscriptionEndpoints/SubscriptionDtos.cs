using System;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    public static SubscriptionPlanDto From(Plan plan) => new()
    {
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = plan.PriceInCents / 100m,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
    };
}

public class SubscriptionDto
{
    public int Id { get; set; }
    /// <summary>The provider's subscription state, e.g. <c>active</c>, <c>canceled</c>.</summary>
    public string State { get; set; } = string.Empty;
    /// <summary>True unless the subscription has ended (canceled, expired, failed to create, trial ended).</summary>
    public bool IsActive { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>The plan's list price per interval.</summary>
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    /// <summary>The recurring amount currently billed for the subscription.</summary>
    public long? BilledPriceInCents { get; set; }
    public string? Currency { get; set; }
    /// <summary>When the next charge is due; null once the subscription has ended.</summary>
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }

    public static SubscriptionDto From(BillingSubscription s) => new()
    {
        Id = s.Id,
        State = s.State,
        IsActive = s.IsLive,
        PlanHandle = s.PlanHandle,
        PlanName = s.PlanName,
        PriceInCents = s.PlanPriceInCents,
        Price = s.PlanPriceInCents / 100m,
        BilledPriceInCents = s.BilledPriceInCents,
        Currency = s.Currency,
        NextBillingAt = s.NextBillingAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
        CreatedAt = s.CreatedAt,
    };
}
