namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A customer record in the billing system.</summary>
public record BillingCustomer(long Id, string? Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

public record NewSubscription(long CustomerId, string PlanHandle, string Reference);
