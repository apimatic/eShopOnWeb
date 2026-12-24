namespace Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;

/// <summary>
/// Result of enrolling a user in a plan. <see cref="AlreadySubscribed"/> is true when
/// an existing active subscription was returned instead of creating a new one.
/// </summary>
public sealed class SubscriptionEnrollment
{
    public SubscriptionEnrollment(CustomerSubscription subscription, bool alreadySubscribed)
    {
        Subscription = subscription;
        AlreadySubscribed = alreadySubscribed;
    }

    public CustomerSubscription Subscription { get; }
    public bool AlreadySubscribed { get; }
}