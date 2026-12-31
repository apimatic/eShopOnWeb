namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">False when the shopper already had this subscription and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
