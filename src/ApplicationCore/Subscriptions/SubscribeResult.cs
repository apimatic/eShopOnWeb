namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Outcome of a subscribe request. <see cref="Created"/> is false when the shopper already held a
/// subscription to the plan and that one was returned instead.
/// </summary>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
