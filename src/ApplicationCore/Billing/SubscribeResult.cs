namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Created">False when the shopper was already subscribed and nothing new was created.</param>
public record SubscribeResult(SubscriptionDetails Subscription, bool Created);
