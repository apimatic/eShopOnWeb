using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The signed-in eShop user, as far as billing is concerned.
/// </summary>
public class Subscriber
{
    public Subscriber(string userName, string email)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(email, nameof(email));

        UserName = userName;
        Email = email;
    }

    public string UserName { get; }
    public string Email { get; }

    /// <summary>
    /// Links the eShop user to their billing customer. Like basket and order buyer ids it is based on
    /// the user name, which (unlike the Identity user id) survives a re-seeded or in-memory database.
    /// </summary>
    public string BillingReference => UserName.Trim().ToLowerInvariant();
}
