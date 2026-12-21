namespace Microsoft.eShopWeb.ApplicationCore.Models.Billing;

/// <summary>
/// The minimum customer information needed to create a billing-system customer for an
/// eShopOnWeb user. <see cref="Reference"/> is the stable user key from the JWT and is
/// used for idempotent customer lookup rather than a mutable email address.
/// </summary>
public sealed record SubscriptionCustomer(
    string Reference,
    string Email,
    string FirstName,
    string LastName);
