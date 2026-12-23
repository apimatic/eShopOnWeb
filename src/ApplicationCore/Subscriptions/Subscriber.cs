using System;
using System.Security.Cryptography;
using System.Text;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user in their role as a billing customer.
/// </summary>
public class Subscriber
{
    private const string ReferencePrefix = "eshoponweb-";

    public Subscriber(string userName, string? email)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        UserName = userName;
        Email = string.IsNullOrWhiteSpace(email) ? userName : email;
        BillingReference = ReferencePrefix + Hash(userName);
    }

    public string UserName { get; }

    public string Email { get; }

    /// <summary>
    /// The unique key linking this user to one billing customer. It is derived from the user name, the same
    /// key baskets and orders use, so no local mapping has to be stored or kept in sync. It is hashed because
    /// references travel in URLs, which end up in logs, and user names are email addresses.
    /// </summary>
    public string BillingReference { get; }

    private static string Hash(string userName)
    {
        // User names are case-insensitive, so casing must not lead to a second customer.
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant()));
        return Convert.ToHexString(bytes, 0, 16).ToLowerInvariant();
    }
}
