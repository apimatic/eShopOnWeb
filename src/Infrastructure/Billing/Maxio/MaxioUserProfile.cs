namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// The eShopOnWeb identity of the caller, resolved from the JWT, used to
/// provision and address the caller's Maxio customer.
/// </summary>
/// <param name="UserId">The stable eShopOnWeb (ASP.NET Identity) user id.</param>
/// <param name="UserName">The account user name (email-style in eShopOnWeb).</param>
/// <param name="Email">The account email address.</param>
/// <param name="FirstName">A derived first name for the Maxio customer record.</param>
/// <param name="LastName">A derived last name for the Maxio customer record.</param>
public record MaxioUserProfile(
    string UserId,
    string? UserName,
    string? Email,
    string FirstName,
    string LastName)
{
    /// <summary>
    /// The Maxio customer reference for this user. Maxio enforces uniqueness of
    /// the reference per site, which makes customer provisioning idempotent.
    /// The "eshop-" prefix namespaces eShopOnWeb customers on shared sites.
    /// </summary>
    public string CustomerReference => $"eshop-{UserId}";
}