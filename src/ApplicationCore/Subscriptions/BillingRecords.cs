namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>An eShopOnWeb user who can hold subscriptions.</summary>
public record Subscriber(string UserName, string Email);

/// <summary>A customer record held by the billing provider.</summary>
public record BillingCustomer(long Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

public record NewSubscription(long CustomerId, string PlanHandle, string Reference);

/// <summary>
/// Outcome of a subscribe request. <paramref name="Created"/> is false when the user already held
/// the subscription and nothing new was created.
/// </summary>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
