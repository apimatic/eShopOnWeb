namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record BillingUser(
    string Reference,
    string Email,
    string FirstName,
    string LastName);
