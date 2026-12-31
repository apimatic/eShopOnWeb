namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The authenticated eShopOnWeb user on whose behalf billing calls are made.
/// </summary>
public record Subscriber(string UserName, string Email);

/// <summary>
/// A customer record in the billing system.
/// </summary>
public record BillingCustomer(long Id, string? Reference);

/// <summary>
/// Outcome of a subscribe request. <paramref name="Created"/> is false when the shopper
/// already held a live subscription to the plan and nothing new was created.
/// </summary>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
