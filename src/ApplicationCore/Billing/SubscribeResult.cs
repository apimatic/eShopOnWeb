namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Subscription">The subscriber's subscription to the requested plan.</param>
/// <param name="Created">False when the subscriber already had it and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
