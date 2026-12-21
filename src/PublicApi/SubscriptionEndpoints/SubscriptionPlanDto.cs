namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan (Maxio product) as exposed by the subscription-plans endpoint.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>The Maxio product id.</summary>
    public int Id { get; set; }

    /// <summary>The stable Maxio API handle — pass this to POST /api/subscriptions.</summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>The recurring price, in integer cents.</summary>
    public int PriceInCents { get; set; }

    /// <summary>The recurring price as a decimal amount (cents / 100).</summary>
    public decimal Price { get; set; }

    /// <summary>Recurring interval count, e.g. 1 with <see cref="IntervalUnit"/> "month" = monthly.</summary>
    public int Interval { get; set; }

    /// <summary>"month" or "day", per the Maxio Interval-Unit schema.</summary>
    public string? IntervalUnit { get; set; }

    public int? TrialPriceInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }

    /// <summary>Whether Maxio requires a payment method for this plan.</summary>
    public bool RequireCreditCard { get; set; }

    public bool Taxable { get; set; }
}