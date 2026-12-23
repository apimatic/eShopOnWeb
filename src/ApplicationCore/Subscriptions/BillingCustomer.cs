namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public record BillingCustomer(long Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

public record NewSubscription(long CustomerId, string PlanHandle, string Reference);

/// <summary>
/// Outcome of a subscribe request.
/// </summary>
/// <param name="Subscription">The subscription now in place for the requested plan.</param>
/// <param name="Created">False when the subscriber already had it, so nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
