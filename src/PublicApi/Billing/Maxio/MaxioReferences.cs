using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// The business keys Maxio holds for this store's records. They are deterministic functions of who is
/// asking and what for, so any repeat (double click, retry, restart, another instance) computes the same
/// key and finds the same record. ⚠ Changing either encoding after go-live orphans every existing
/// customer and subscription.
/// </summary>
public static class MaxioReferences
{
    private const string CustomerPrefix = "eshop-";

    /// <summary>
    /// The Maxio customer <c>reference</c> for an eShopOnWeb user. Keyed by the identity user name (the
    /// token's name claim), which is unique and survives restarts — unlike the identity row id, which the
    /// in-memory store regenerates on every start. Hashed so the user's email is not the reference itself.
    /// </summary>
    public static string ForCustomer(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required.", nameof(userName));
        }

        // Same normalization ASP.NET Core Identity applies to user names (case-insensitive uniqueness).
        var normalized = userName.Trim().ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return CustomerPrefix + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>The Maxio subscription <c>reference</c>: one subscription per (customer, plan).</summary>
    public static string ForSubscription(string customerReference, string planHandle) =>
        $"{customerReference}-{planHandle}";
}
