using System;
using System.Security.Cryptography;
using System.Text;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>The shopper, as the billing provider knows them.</summary>
public class Subscriber
{
    private const string FALLBACK_LAST_NAME = "Customer";

    /// <param name="userName">The authenticated user name. eShopOnWeb identifies buyers by it, and unlike the identity
    /// row's id it stays the same when the database is recreated.</param>
    /// <param name="email">Where billing mail goes.</param>
    public Subscriber(string userName, string email)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Email = Guard.Against.NullOrWhiteSpace(email, nameof(email));
        Reference = CreateReference(userName);

        // eShopOnWeb does not collect names, and the provider requires both parts.
        var at = email.IndexOf('@');
        FirstName = at > 0 ? email[..at] : email;
        LastName = FALLBACK_LAST_NAME;
    }

    /// <summary>Stable key for this shopper at the provider. Hashed, so it is safe to log.</summary>
    public string Reference { get; }
    public string Email { get; }
    public string FirstName { get; }
    public string LastName { get; }

    private static string CreateReference(string userName)
    {
        // The token keeps the casing typed at login, so normalize the way ASP.NET Core Identity does.
        var normalized = userName.Normalize().ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"eshop-{Convert.ToHexString(hash)[..32].ToLowerInvariant()}";
    }
}
