using System;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }

    /// <summary>Maxio subscription state (e.g. <c>active</c>, <c>past_due</c>, <c>canceled</c>).</summary>
    public string? State { get; set; }

    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    /// <summary>When the next regularly scheduled charge will be attempted (site time zone offset preserved).</summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public static SubscriptionDto From(BillingSubscription s) => new()
    {
        Id = s.Id,
        Reference = s.Reference,
        PlanHandle = s.PlanHandle,
        PlanName = s.PlanName,
        State = s.State,
        PriceInCents = s.PriceInCents,
        Price = s.PriceInCents / 100m,
        Currency = s.Currency,
        Interval = s.Interval,
        IntervalUnit = s.IntervalUnit,
        NextBillingAt = s.NextBillingAt,
        CreatedAt = s.CreatedAt,
    };
}
