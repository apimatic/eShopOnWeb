namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Details used to register a shopper with the billing system.
/// </summary>
/// <param name="Reference">Our unique key for the customer; the billing system rejects duplicates.</param>
public record BillingCustomer(string Reference, string FirstName, string LastName, string Email);
