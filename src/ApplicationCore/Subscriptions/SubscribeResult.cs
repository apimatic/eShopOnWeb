namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public enum SubscribeOutcome
{
    Created,
    AlreadySubscribed,

    /// <summary>The provider may or may not have created the subscription; it is settled on the next attempt.</summary>
    PendingConfirmation
}

public record SubscribeResult(SubscribeOutcome Outcome, CustomerSubscription? Subscription);
