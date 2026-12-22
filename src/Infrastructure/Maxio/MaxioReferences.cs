using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Builds the deterministic Maxio <c>reference</c> values that make the
/// integration idempotent: every eShopOnWeb user maps to exactly one Maxio
/// customer via "eshop-&lt;sanitized-username&gt;".
/// </summary>
public static class MaxioReferences
{
    /// <summary>Prefix for the deterministic Maxio customer reference.</summary>
    public const string CustomerReferencePrefix = "eshop";

    /// <summary>Builds the customer reference for an eShopOnWeb user name.</summary>
    public static string BuildCustomerReference(string userName) =>
        $"{CustomerReferencePrefix}-{SanitizeReference(userName)}";

    /// <summary>
    /// Makes an arbitrary user name safe and deterministic as a Maxio reference:
    /// lower-case ASCII letters/digits, single dashes elsewhere, bounded length
    /// (long inputs are truncated and disambiguated with a stable hash suffix).
    /// </summary>
    public static string SanitizeReference(string value)
    {
        var builder = new StringBuilder(value.Length);
        var lastWasDash = false;

        foreach (var character in value.Trim().ToLowerInvariant())
        {
            if (character < 128 && char.IsLetterOrDigit(character))
            {
                builder.Append(character);
                lastWasDash = false;
            }
            else if (builder.Length > 0 && !lastWasDash)
            {
                builder.Append('-');
                lastWasDash = true;
            }
        }

        var sanitized = builder.ToString().Trim('-');
        if (sanitized.Length == 0)
        {
            sanitized = "user";
        }

        if (sanitized.Length > 180)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim().ToLowerInvariant())))
                .ToLowerInvariant();
            sanitized = $"{sanitized[..171]}-{hash[..8]}";
        }

        return sanitized;
    }
}