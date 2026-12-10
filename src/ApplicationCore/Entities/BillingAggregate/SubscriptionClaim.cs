namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Claim taken before a subscription is created in Maxio: one per shopper and plan.
/// </summary>
public class SubscriptionClaim
{
    public string Shopper { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string SubscriptionReference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
}
