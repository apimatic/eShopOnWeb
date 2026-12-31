namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Created">False when the user was already enrolled and the existing subscription is returned.</param>
public record SubscribeResult(Subscription Subscription, bool Created);
