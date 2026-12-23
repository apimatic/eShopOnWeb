namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The billing system's record of an eShopOnWeb shopper.
/// </summary>
public sealed record BillingCustomer(long Id, string? Reference, string? Email);

/// <summary>
/// Data needed to open a customer record in the billing system.
/// </summary>
/// <param name="Reference">Our own unique key for the shopper; the billing system guarantees one customer per reference.</param>
public sealed record NewBillingCustomer(string Reference, string Email, string FirstName, string LastName);
