using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Derives the Maxio customer <c>reference</c> for a storefront user. Maxio holds a reference unique
/// per site, so it is the key that makes "ensure a customer exists" converge: the same user always
/// maps to the same reference, across restarts and instances.
/// <para>
/// Derived from the authenticated user name only (the token's name claim) — the local user id is not
/// stable under the in-memory database. Normalized because Identity user names are case-insensitive,
/// and hashed so the reference is short, fixed-format and does not carry the user's email.
/// </para>
/// </summary>
public static class MaxioCustomerReference
{
    private const string Prefix = "eshop-";

    public static string For(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required.", nameof(userName));
        }

        var normalized = userName.Trim().ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        // 16 bytes (128 bits) of the digest: collision-free in practice, 38 characters in total.
        return Prefix + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }
}
