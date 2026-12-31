namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public enum SubscribeOutcome
{
    /// <summary>A new subscription was created by this request.</summary>
    Created,

    /// <summary>The shopper already held the plan; nothing was created.</summary>
    AlreadySubscribed,

    /// <summary>The provider has not confirmed the subscription yet. Repeating the request is safe.</summary>
    AwaitingConfirmation
}

/// <param name="Subscription">Null only while the outcome is <see cref="SubscribeOutcome.AwaitingConfirmation"/>.</param>
public record SubscribeResult(SubscribeOutcome Outcome, ShopperSubscription? Subscription);
