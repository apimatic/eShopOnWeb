namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Created">False when the shopper already held the plan and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
