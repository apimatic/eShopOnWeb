namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A customer record in the Maxio billing system.
/// </summary>
public sealed record MaxioCustomer(
    long Id,
    string? Reference,
    string Email,
    string? FirstName,
    string? LastName);