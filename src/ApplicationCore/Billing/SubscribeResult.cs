namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Created">False when the shopper already had this plan and the existing subscription was returned.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
