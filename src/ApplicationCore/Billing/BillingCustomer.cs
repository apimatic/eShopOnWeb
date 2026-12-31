namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The details needed to register a shopper with the billing system.
/// </summary>
/// <param name="Reference">Our stable identifier for the shopper; unique in the billing system.</param>
public record BillingCustomer(string Reference, string FirstName, string LastName, string Email);
