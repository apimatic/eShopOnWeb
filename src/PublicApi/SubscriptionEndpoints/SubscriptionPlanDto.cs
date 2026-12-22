namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan available for subscription.
/// </summary>
public class SubscriptionPlanDto
{
    public long Id { get; set; }

    public string? Handle { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public long PriceInCents { get; set; }

    public int Interval { get; set; }

    /// <summary>"month" or "day".</summary>
    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>Whether a payment method is required to subscribe to this plan.</summary>
    public bool RequireCreditCard { get; set; }

    public bool Taxable { get; set; }

    public long? InitialChargeInCents { get; set; }

    public long? TrialPriceInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }
}