namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>The signed-in eShopOnWeb user acting on their subscriptions.</summary>
public record Subscriber(string UserName, string Email);

/// <param name="Created">False when the shopper already held this plan and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
