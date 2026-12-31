namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Created">False when the shopper already held a current subscription to the plan, which is returned unchanged.</param>
public record SubscribeResult(Subscription Subscription, bool Created);
