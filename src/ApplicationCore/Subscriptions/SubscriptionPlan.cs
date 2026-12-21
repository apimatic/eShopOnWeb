namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A purchasable recurring plan, projected from a Maxio product.
/// </summary>
public sealed class SubscriptionPlan
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public int BillingInterval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public int ProductId { get; set; }

    public string BillingPeriod => BillingInterval == 1 ? IntervalUnit : $"{BillingInterval} {IntervalUnit}s";
}
