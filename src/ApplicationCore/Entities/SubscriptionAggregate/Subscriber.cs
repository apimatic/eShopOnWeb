using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// The shopper as the billing provider knows them.
/// </summary>
/// <param name="Reference">Stable key linking the eShopOnWeb account to the provider's customer record.</param>
public record Subscriber(string Reference, string Email, string FirstName, string LastName)
{
    public static Subscriber FromAccount(string userName, string? email)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var contactEmail = string.IsNullOrWhiteSpace(email) ? userName : email;
        var localPart = contactEmail.Split('@')[0];

        // The account holds no personal names, and the provider requires them.
        return new Subscriber(
            userName.ToLowerInvariant(),
            contactEmail,
            string.IsNullOrWhiteSpace(localPart) ? userName : localPart,
            "eShopOnWeb");
    }
}
