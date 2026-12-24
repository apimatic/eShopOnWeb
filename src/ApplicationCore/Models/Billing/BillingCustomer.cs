namespace Microsoft.eShopWeb.ApplicationCore.Models.Billing;

/// <summary>
/// The eShopOnWeb identity that owns a Maxio customer record.
/// Reference is the stable, application-owned identifier stored in Maxio.
/// </summary>
public sealed record BillingCustomer(
    string Reference,
    string Email,
    string FirstName,
    string LastName);