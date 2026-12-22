namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan (Maxio product) available to subscribe to.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>Maxio product id.</summary>
    public long Id { get; set; }

    /// <summary>Stable handle identifying the plan.</summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Recurring price, in cents.</summary>
    public long PriceInCents { get; set; }

    /// <summary>Numerical billing interval (e.g. 1).</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit (e.g. "month").</summary>
    public string? IntervalUnit { get; set; }
}