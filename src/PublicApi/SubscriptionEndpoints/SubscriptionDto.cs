using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlan p) => new()
    {
        Handle = p.Handle, Name = p.Name, Description = p.Description, PriceInCents = p.PriceInCents,
        Price = p.PriceInCents / 100m, Interval = p.Interval, IntervalUnit = p.IntervalUnit
    };
}

public class SubscriptionDto
{
    public long Id { get; set; }
    public long SubscriptionId => Id;
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string State { get; set; } = "";
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }

    public static SubscriptionDto From(UserSubscription s) => new()
    {
        Id = s.SubscriptionId, PlanHandle = s.PlanHandle, PlanName = s.PlanName, PriceInCents = s.PriceInCents,
        Price = s.PriceInCents / 100m, State = s.State, NextBillingDate = s.NextBillingDate,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt, CanceledAt = s.CanceledAt
    };
}
