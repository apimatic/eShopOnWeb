namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Created">False when the user already held the subscription and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
