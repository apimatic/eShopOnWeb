using System;
using System.Security.Cryptography;
using System.Text;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user on whose behalf billing operations are performed.
/// </summary>
public class Subscriber
{
    private const int HASH_LENGTH = 32;

    public Subscriber(string userName, string email)
    {
        UserName = Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Email = Guard.Against.NullOrWhiteSpace(email, nameof(email));

        // The user name is the identity the rest of the shop keys on (baskets, orders, JWTs) and, unlike the
        // Identity row id, it survives a database rebuild. Hashing keeps the reference bounded in length,
        // URL-safe, and free of personal data.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(UserName.Trim().ToUpperInvariant()));
        CustomerReference = $"eshop-{Convert.ToHexString(hash)[..HASH_LENGTH].ToLowerInvariant()}";
    }

    public string UserName { get; }
    public string Email { get; }

    /// <summary>
    /// Deterministic key linking this user to exactly one customer in the billing system.
    /// </summary>
    public string CustomerReference { get; }
}
