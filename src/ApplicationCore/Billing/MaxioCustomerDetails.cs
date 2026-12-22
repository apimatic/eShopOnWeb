namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>Payload for creating a Maxio customer.</summary>
public record MaxioCustomerDetails(
    string Reference,
    string Email,
    string FirstName,
    string LastName,
    string? Organization);