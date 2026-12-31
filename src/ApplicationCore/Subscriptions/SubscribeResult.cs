namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Subscription">The subscription the caller now holds for the plan.</param>
/// <param name="AlreadySubscribed">True when it existed already and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool AlreadySubscribed);
