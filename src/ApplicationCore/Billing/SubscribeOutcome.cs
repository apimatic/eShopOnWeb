namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public enum SubscribeOutcome
{
    /// <summary>This request created the subscription.</summary>
    Created,

    /// <summary>The shopper already had this subscription (a repeat / double-click); nothing was created.</summary>
    AlreadySubscribed,

    /// <summary>
    /// The enrollment was sent (by this or a concurrent request) but is not confirmed yet. It is not a failure;
    /// repeating the request, or reading the shopper's subscriptions, settles it.
    /// </summary>
    Pending
}
