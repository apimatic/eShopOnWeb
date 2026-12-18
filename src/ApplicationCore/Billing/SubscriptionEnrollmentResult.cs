namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed class SubscriptionEnrollmentResult
{
    public SubscriptionEnrollmentResult(SubscriptionInfo subscription, bool alreadyExisted)
    {
        Subscription = subscription;
        AlreadyExisted = alreadyExisted;
    }

    public SubscriptionInfo Subscription { get; }
    public bool AlreadyExisted { get; }
}
