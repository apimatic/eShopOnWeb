namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Created">False when the shopper was already subscribed to the plan.</param>
public record SubscribeResult(BillingSubscription Subscription, bool Created);
