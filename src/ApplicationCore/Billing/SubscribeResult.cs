namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">False when the shopper was already subscribed and the existing subscription is returned.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
