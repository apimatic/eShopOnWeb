namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Subscription">The subscription now in force for the requested plan.</param>
/// <param name="Created">False when the shopper already held this subscription.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
