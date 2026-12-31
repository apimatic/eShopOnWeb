using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb user on whose behalf billing operations are performed.
/// </summary>
public class Subscriber
{
    public Subscriber(string userName, string email)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(email, nameof(email));

        CustomerReference = userName.Trim().ToLowerInvariant();
        Email = email.Trim();
    }

    /// <summary>
    /// The key linking the user to their billing customer. User names are what baskets and orders are
    /// keyed on too; they are case-insensitive, so the reference is normalised to stop
    /// "Jo@x.com" and "jo@x.com" becoming two customers.
    /// </summary>
    public string CustomerReference { get; }

    public string Email { get; }
}
