namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Result of a subscribe operation. <see cref="Created"/> is false when the shopper
/// was already subscribed (the operation is idempotent) and the existing subscription
/// is returned instead of creating a duplicate.
/// </summary>
public class SubscribeOutcome
{
    public SubscribeOutcome(Subscription subscription, bool created)
    {
        Subscription = subscription;
        Created = created;
    }

    public Subscription Subscription { get; }

    public bool Created { get; }
}