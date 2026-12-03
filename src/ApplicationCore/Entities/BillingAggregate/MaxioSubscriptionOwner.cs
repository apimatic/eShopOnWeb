namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Records which shop user owns a Maxio subscription. Epoch counts settled writes so a later repeat of an operation gets a new claim key.
/// </summary>
public class MaxioSubscriptionOwner
{
    public int SubscriptionId { get; set; }
    public string OwnerUserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public int Epoch { get; set; }
}
