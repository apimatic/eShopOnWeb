using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user as the billing system knows them.
/// </summary>
/// <param name="Reference">Stable, unique key that links the eShopOnWeb user to their billing customer.</param>
public record Subscriber(string Reference, string Email, string FirstName, string LastName)
{
    private const string FallbackLastName = "Shopper";

    /// <summary>
    /// eShopOnWeb identifies a shopper by user name (it is also the basket and order BuyerId). Unlike the
    /// identity row id it survives a database re-seed, so it is used as the billing reference. It is lower-cased
    /// because sign-in is case-insensitive and the token carries whatever casing the user typed.
    /// </summary>
    public static Subscriber FromUser(string userName, string? email)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var reference = userName.Trim().ToLowerInvariant();
        var address = string.IsNullOrWhiteSpace(email) ? reference : email.Trim();

        // eShopOnWeb does not collect personal names, but billing customers require them.
        var localPart = address.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? address : localPart;

        return new Subscriber(reference, address, firstName, FallbackLastName);
    }
}
