namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Created">False when the shopper already had this subscription and it was returned as is.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
