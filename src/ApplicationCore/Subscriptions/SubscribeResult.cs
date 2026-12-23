namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Subscription">The subscriber's current subscription to the requested plan.</param>
/// <param name="Created">False when the subscriber was already enrolled and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
