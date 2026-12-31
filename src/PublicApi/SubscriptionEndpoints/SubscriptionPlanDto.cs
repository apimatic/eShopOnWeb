namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Identifies the plan when subscribing.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>Price per billing period, in units of <see cref="Currency"/> (e.g. dollars, not cents).</summary>
    public decimal Price { get; set; }
    public string Currency { get; set; } = string.Empty;

    /// <summary>A billing period is this many <see cref="BillingIntervalUnit"/>s.</summary>
    public int BillingInterval { get; set; }
    public string BillingIntervalUnit { get; set; } = string.Empty;
    public decimal SetupFee { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }

    /// <summary>True for plans that cannot be subscribed to here, as payment methods are not captured.</summary>
    public bool RequiresPaymentMethod { get; set; }
}
