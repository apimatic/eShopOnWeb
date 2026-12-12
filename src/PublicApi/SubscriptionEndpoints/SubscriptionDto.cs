using System;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    /// <summary>The billing provider's subscription id.</summary>
    public long Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>Recurring price per billing interval.</summary>
    public decimal? Price { get; set; }
    public long? PriceInCents { get; set; }
    public string? Currency { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    /// <summary>Billing-provider state, for example <c>active</c>, <c>past_due</c>, <c>canceled</c>.</summary>
    public string? State { get; set; }
    /// <summary>When the next charge will be attempted; null when no further billing is scheduled.</summary>
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }

    public static SubscriptionDto From(SubscriptionDetails details) => new()
    {
        Id = details.Id,
        PlanHandle = details.PlanHandle,
        PlanName = details.PlanName,
        Price = details.PriceInCents / 100m,
        PriceInCents = details.PriceInCents,
        Currency = details.Currency,
        Interval = details.Interval,
        IntervalUnit = details.IntervalUnit,
        State = details.State,
        NextBillingAt = details.NextBillingAt,
        CurrentPeriodEndsAt = details.CurrentPeriodEndsAt,
        CreatedAt = details.CreatedAt,
    };
}
