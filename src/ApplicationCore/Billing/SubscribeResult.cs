namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Subscription">The user's subscription to the requested plan.</param>
/// <param name="Created">False when the user was already subscribed and nothing new was created.</param>
public record SubscribeResult(PlanSubscription Subscription, bool Created);
