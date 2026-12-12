using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public int Id { get; set; }

    /// <summary>The billing system's subscription state, e.g. <c>active</c>, <c>past_due</c>, <c>canceled</c>.</summary>
    public string State { get; set; } = string.Empty;

    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    /// <summary>When the next charge is assessed.</summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }

    public static SubscriptionDto From(SubscriptionDetails details) => new()
    {
        Id = details.SubscriptionId,
        State = details.State,
        PlanHandle = details.ProductHandle,
        PlanName = details.ProductName,
        PriceInCents = details.PriceInCents,
        Price = details.PriceInCents / 100m,
        Currency = details.Currency,
        Interval = details.Interval,
        IntervalUnit = details.IntervalUnit,
        NextBillingAt = details.NextBillingAt,
        CurrentPeriodEndsAt = details.CurrentPeriodEndsAt,
        ActivatedAt = details.ActivatedAt,
        CreatedAt = details.CreatedAt,
    };
}
