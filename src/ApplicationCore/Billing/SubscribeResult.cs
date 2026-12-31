namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">False when the shopper already had it, e.g. on a double-click.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
