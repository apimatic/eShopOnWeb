namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>
    /// Stable handle to pass when subscribing (POST /api/subscriptions).
    /// </summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>
    /// Recurring price in the smallest currency unit (cents).
    /// </summary>
    public long PriceInCents { get; set; }

    public int Interval { get; set; }

    /// <summary>
    /// Billing interval unit, e.g. "month".
    /// </summary>
    public string IntervalUnit { get; set; } = string.Empty;
}