namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Subscription">The subscription the shopper now holds for the requested plan.</param>
/// <param name="AlreadySubscribed">True when an existing subscription was returned and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool AlreadySubscribed);
