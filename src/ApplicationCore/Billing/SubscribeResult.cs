namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="AlreadySubscribed">True when the subscription existed already and nothing new was created.</param>
public record SubscribeResult(BillingSubscription Subscription, bool AlreadySubscribed);
