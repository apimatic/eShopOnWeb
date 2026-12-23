namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Subscription">The user's subscription to the requested plan.</param>
/// <param name="AlreadySubscribed">True when the subscription existed before this request, so nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool AlreadySubscribed);
