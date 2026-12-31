using System;
using System.Security.Cryptography;
using System.Text;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb user a billing operation is performed for.
/// </summary>
public class Subscriber
{
    public Subscriber(string userName, string email)
    {
        UserName = Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Email = Guard.Against.NullOrWhiteSpace(email, nameof(email));
        BillingReference = CreateReference(userName);
    }

    public string UserName { get; }
    public string Email { get; }

    /// <summary>
    /// Identifies this user in the billing system. It is derived from the user name, the same key orders and
    /// baskets use, so the link between the two systems needs no local storage and survives a database reset.
    /// Hashing keeps it within the billing system's length limit and keeps email addresses out of request URLs.
    /// </summary>
    public string BillingReference { get; }

    private static string CreateReference(string userName)
    {
        // User names are case-insensitive, and tokens carry whatever casing was typed at sign-in.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToUpperInvariant()));
        return $"eshopweb-{Convert.ToHexString(hash, 0, 16).ToLowerInvariant()}";
    }
}
