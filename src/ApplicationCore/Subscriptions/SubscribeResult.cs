namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Subscription">The subscription the shopper now holds for the requested plan.</param>
/// <param name="Created">False when the shopper already held it and nothing new was created.</param>
public sealed record SubscribeResult(CustomerSubscription Subscription, bool Created);
