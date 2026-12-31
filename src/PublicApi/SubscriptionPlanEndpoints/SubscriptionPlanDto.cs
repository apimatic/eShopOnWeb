namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Identifies the plan when subscribing to it.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>The amount charged every <see cref="Interval"/> <see cref="IntervalUnit"/>s.</summary>
    public decimal Price { get; set; }
    public string? Currency { get; set; }
    public int Interval { get; set; }

    /// <summary>"month" or "day".</summary>
    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>Plans that require a payment method cannot be subscribed to through this API.</summary>
    public bool RequiresPaymentMethod { get; set; }
}
