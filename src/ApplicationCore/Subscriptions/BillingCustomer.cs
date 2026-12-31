namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A customer record held by the billing system.
/// </summary>
public record BillingCustomer(long Id, string? Reference);

/// <summary>
/// The details needed to create a customer. <paramref name="Reference"/> is unique per customer.
/// </summary>
public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);
