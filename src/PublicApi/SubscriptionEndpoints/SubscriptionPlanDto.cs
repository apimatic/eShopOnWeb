namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// One subscribable plan (a Maxio product inside the configured product family) as exposed by
/// GET /api/subscription-plans.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>Stable plan handle — the value POST /api/subscriptions takes.</summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public long? PriceInCents { get; set; }

    public int? Interval { get; set; }

    /// <summary>Billing interval unit wire value (e.g. "months").</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>Whether the plan requires a credit card at signup.</summary>
    public bool RequireCreditCard { get; set; }
}