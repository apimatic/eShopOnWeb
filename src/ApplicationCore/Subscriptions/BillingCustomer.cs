namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public record BillingCustomer(long Id, string Reference);

/// <summary>
/// The outcome of a subscribe request.
/// </summary>
/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">False when the shopper already had it and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
