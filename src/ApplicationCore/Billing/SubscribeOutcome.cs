namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>How a subscribe request was settled.</summary>
public enum SubscribeOutcome
{
    /// <summary>A new subscription was created by this request.</summary>
    Created,

    /// <summary>The shopper already had this subscription (e.g. a double-click); nothing new was created.</summary>
    AlreadySubscribed,

    /// <summary>
    /// The billing system may have created the subscription but the result could not be confirmed yet.
    /// The request is recorded and is settled by the next subscribe or my-subscriptions call.
    /// </summary>
    PendingConfirmation,
}
