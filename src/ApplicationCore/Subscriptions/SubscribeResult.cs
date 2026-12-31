namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Outcome of a subscribe request. <paramref name="AlreadySubscribed"/> is true when the shopper
/// already held the plan and nothing new was created.
/// </summary>
public record SubscribeResult(CustomerSubscription Subscription, bool AlreadySubscribed);
