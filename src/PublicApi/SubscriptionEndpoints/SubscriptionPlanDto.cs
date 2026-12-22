namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan offered by the configured Maxio product family.
/// </summary>
public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Recurring price in cents (e.g. 29900 = $299.00/month).</summary>
    public long PriceInCents { get; set; }

    /// <summary>Numerical interval, e.g. 1 with IntervalUnit "month".</summary>
    public int Interval { get; set; }

    /// <summary>Interval unit: month or day.</summary>
    public string IntervalUnit { get; set; } = string.Empty;

    public long? InitialChargeInCents { get; set; }

    public long? TrialPriceInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }

    /// <summary>Whether a credit card is required at signup.</summary>
    public bool RequireCreditCard { get; set; }

    public bool? Taxable { get; set; }
}