namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Created">False when the shopper already had a current subscription to the plan.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
