namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public enum SubscribeOutcome
{
    /// <summary>A new subscription was created.</summary>
    Created,

    /// <summary>The shopper already had a subscription to this plan; nothing was created.</summary>
    AlreadySubscribed,

    /// <summary>The provider has not confirmed the enrollment yet. Repeating the request is safe.</summary>
    AwaitingConfirmation
}

public record SubscribeResult(SubscribeOutcome Outcome, CustomerSubscription? Subscription)
{
    public static readonly SubscribeResult Awaiting = new(SubscribeOutcome.AwaitingConfirmation, null);
}
