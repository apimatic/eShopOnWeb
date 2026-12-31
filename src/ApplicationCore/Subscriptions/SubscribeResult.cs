namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Created">False when the shopper already had an ongoing subscription to the plan.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
