namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The identity of an eShopOnWeb user as represented in the Maxio billing system.
/// </summary>
/// <param name="Reference">
/// Unique identifier of the user in eShopOnWeb. Stored as the Maxio customer "reference",
/// which is the stable join key between the two systems.
/// </param>
/// <param name="Email">Contact email used for Maxio customer records and billing communications.</param>
/// <param name="FirstName">First name reported to Maxio (derived from the user's account when not collected).</param>
/// <param name="LastName">Last name reported to Maxio (derived from the user's account when not collected).</param>
public sealed record MaxioCustomerIdentity(
    string Reference,
    string Email,
    string FirstName,
    string LastName);