namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public class SubscriptionSignupResult
{
    public SubscriptionSignupResult(SubscriptionInfo subscription, bool created)
    {
        Subscription = subscription;
        Created = created;
    }

    public SubscriptionInfo Subscription { get; }
    public bool Created { get; }
}
