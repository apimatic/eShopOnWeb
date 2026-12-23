using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user as the billing system needs to know them.
/// </summary>
/// <param name="Reference">
/// Stable unique key linking the eShopOnWeb user to the billing customer.
/// </param>
public record Subscriber(string Reference, string Email, string FirstName, string LastName)
{
    private const string PlaceholderLastName = "eShopOnWeb";

    /// <summary>
    /// Builds a subscriber from an Identity account. The user name is used as the reference
    /// because, unlike the Identity row id, it survives a re-seed of the user database.
    /// eShopOnWeb does not capture personal names, so they are derived.
    /// </summary>
    public static Subscriber FromAccount(string userName, string? email)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var address = string.IsNullOrWhiteSpace(email) ? userName : email;
        var at = address.IndexOf('@');
        var firstName = at > 0 ? address[..at] : address;

        return new Subscriber(userName.Trim().ToLowerInvariant(), address, firstName, PlaceholderLastName);
    }
}
