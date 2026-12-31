namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Created">False when the shopper already had this subscription and it was returned unchanged.</param>
public record SubscribeResult(ShopperSubscription Subscription, bool Created);
