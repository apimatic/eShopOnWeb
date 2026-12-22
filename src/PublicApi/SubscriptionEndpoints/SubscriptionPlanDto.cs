namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan offered by the Maxio product family configured for this deployment.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>Stable handle used when subscribing. Maxio reassigns numeric ids on re-seed.</summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Recurring price in the smallest currency unit (cents).</summary>
    public long PriceInCents { get; set; }

    /// <summary>Number of <see cref="IntervalUnit"/> between billings.</summary>
    public int Interval { get; set; }

    /// <summary>Unit of <see cref="Interval"/>: day, month or year.</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>Human-readable billing cycle, for example "1 month".</summary>
    public string BillingCycle => Interval <= 0
        ? string.Empty
        : $"{Interval} {IntervalUnit}{(Interval == 1 ? string.Empty : "s")}";

    /// <summary>
    /// True when Maxio requires a payment method before this plan can be subscribed to. Plans
    /// seeded for this demo are configured so that it is false, so subscribing needs no card.
    /// </summary>
    public bool RequiresPaymentMethod { get; set; }

    public bool Taxable { get; set; }
}