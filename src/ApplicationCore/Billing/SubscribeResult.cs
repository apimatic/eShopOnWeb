namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Subscription">The shopper's current subscription to the requested plan.</param>
/// <param name="AlreadyExisted">True when the shopper was already subscribed and nothing new was created.</param>
public record SubscribeResult(PlanSubscription Subscription, bool AlreadyExisted);
