namespace Microsoft.eShopWeb.ApplicationCore.Subscription;

public class SubscribeResult
{
    public SubscriptionInfo Subscription { get; set; } = new();
    public bool Created { get; set; }
}
