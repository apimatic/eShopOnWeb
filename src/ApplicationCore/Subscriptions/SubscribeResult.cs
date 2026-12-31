namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Created">False when the subscriber already held the plan and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
