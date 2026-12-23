using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user as the billing system knows them.
/// </summary>
public record Subscriber(string Reference, string Email, string FirstName, string LastName)
{
    private const string ReferencePrefix = "eshop:";

    /// <summary>
    /// Builds a subscriber from the user name, which (like basket and order buyer ids) is the stable
    /// identity of a user. Identity's numeric/GUID ids are not used because they change whenever the
    /// database is re-created, which would duplicate billing customers.
    /// </summary>
    public static Subscriber ForUser(string userName, string? email = null)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var normalizedName = userName.Trim().ToLowerInvariant();
        var contactEmail = string.IsNullOrWhiteSpace(email) ? userName.Trim() : email.Trim();

        // Billing customers require a first and last name; eShopOnWeb does not collect either.
        var localPart = contactEmail.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? normalizedName : localPart;

        return new Subscriber(ReferencePrefix + normalizedName, contactEmail, firstName, "(eShopOnWeb)");
    }
}
