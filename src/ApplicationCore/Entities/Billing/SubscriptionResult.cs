namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// Outcome of a subscribe request: the subscription itself plus whether it was
/// newly created (<see cref="WasCreated"/> = true) or an existing enrollment was
/// returned idempotently (false).
/// </summary>
public class SubscriptionResult
{
    public SubscriptionResult(UserSubscription subscription, bool wasCreated)
    {
        Subscription = subscription;
        WasCreated = wasCreated;
    }

    public UserSubscription Subscription { get; }

    public bool WasCreated { get; }
}