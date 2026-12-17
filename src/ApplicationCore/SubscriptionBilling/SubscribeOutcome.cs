using System;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public sealed class SubscribeOutcome
{
    public SubscribeOutcome(BillingSubscription subscription, bool alreadyExisted)
    {
        Subscription = subscription;
        AlreadyExisted = alreadyExisted;
    }

    public BillingSubscription Subscription { get; }
    public bool AlreadyExisted { get; }
}
