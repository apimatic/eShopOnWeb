namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public long Id { get; set; }

    /// <summary>Stable handle used to subscribe (e.g. "eshop-pro").</summary>
    public string? Handle { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public long PriceInCents { get; set; }

    /// <summary>Recurring price expressed in whole currency units (e.g. 299.00).</summary>
    public decimal Price { get; set; }

    public int Interval { get; set; }

    /// <summary>Billing interval unit: "month" or "day".</summary>
    public string? IntervalUnit { get; set; }

    public long? InitialChargeInCents { get; set; }

    public long? TrialPriceInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }

    public bool RequiresCreditCard { get; set; }

    public bool IsTaxable { get; set; }
}