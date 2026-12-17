namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public class SubscribeResult
{
    public SubscribeResult(BillingSubscription subscription, bool created)
    {
        Subscription = subscription;
        Created = created;
    }

    public BillingSubscription Subscription { get; }
    public bool Created { get; }
}
