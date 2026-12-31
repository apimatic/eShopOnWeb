using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user as the billing system needs to know them.
/// </summary>
/// <param name="Reference">Stable key linking the eShopOnWeb user to their billing customer.</param>
public record Shopper(string Reference, string Email, string FirstName, string LastName)
{
    private const string ReferencePrefix = "eshoponweb:";

    /// <summary>
    /// The reference is derived from the user name rather than the Identity user id, because ids are
    /// regenerated on every start when the in-memory database is used, which would orphan billing records.
    /// </summary>
    public static Shopper ForUser(string userName, string? email)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var contactEmail = string.IsNullOrWhiteSpace(email) ? userName : email;

        // eShopOnWeb accounts carry no personal name, but billing customers require one.
        var firstName = contactEmail.Split('@')[0];

        return new Shopper(
            ReferencePrefix + userName.Trim().ToLowerInvariant(),
            contactEmail,
            string.IsNullOrWhiteSpace(firstName) ? userName : firstName,
            "eShopOnWeb");
    }
}
