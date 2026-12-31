using System;
using System.Security.Cryptography;
using System.Text;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// An eShopOnWeb user in their role as a billing customer.
/// </summary>
public class Subscriber
{
    public Subscriber(string userName, string? email = null)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        UserName = userName;
        Email = string.IsNullOrWhiteSpace(email) ? userName : email;
        Reference = CreateReference(userName);
    }

    public string UserName { get; }

    public string Email { get; }

    /// <summary>
    /// Stable key linking the user to their billing customer. It is derived from the user name, which (as for
    /// baskets and orders) is what identifies a buyer across hosts and restarts. User names are
    /// case-insensitive, and hashing keeps personal data out of URLs and logs.
    /// </summary>
    public string Reference { get; }

    private static string CreateReference(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant()));
        return $"eshopweb-{Convert.ToHexString(hash, 0, 16).ToLowerInvariant()}";
    }
}
