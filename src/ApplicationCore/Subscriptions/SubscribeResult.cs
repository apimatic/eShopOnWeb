namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Created">False when the shopper already held this plan and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
