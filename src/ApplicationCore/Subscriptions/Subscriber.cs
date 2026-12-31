namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The authenticated eShopOnWeb user acting on their own subscriptions.
/// </summary>
public record Subscriber(string UserName, string Email);

/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">False when the shopper was already subscribed and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
