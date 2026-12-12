using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The keys eShopOnWeb sends to Maxio as <c>reference</c> values. They are derived from what a request is for — the
/// user, and the plan they asked for — so every repeat of the same intent carries the same key, across retries,
/// instances and restarts (the in-memory database is never consulted). They are opaque: no personal data ends up in
/// Maxio references, URLs or logs.
/// </summary>
public static class MaxioReferences
{
    private const string CustomerPrefix = "eshop-user-";

    /// <summary>
    /// The customer reference for an eShopOnWeb user name: SHA-256 over the trimmed, upper-cased name (ASP.NET
    /// Identity treats user names case-insensitively), first 128 bits as lowercase hex.
    /// </summary>
    public static string CustomerKey(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required.", nameof(userName));
        }

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToUpperInvariant()));
        return CustomerPrefix + Convert.ToHexString(digest, 0, 16).ToLowerInvariant();
    }

    /// <summary>The subscription reference for one user and one plan.</summary>
    public static string SubscriptionKey(string customerKey, string planHandle) => $"{customerKey}-plan-{planHandle}";

    /// <summary>
    /// First and last name for the Maxio customer record, which requires both. eShopOnWeb accounts carry only an
    /// email, so they come from its local part ("jane.doe@…" → "Jane" / "Doe"); a single-word local part gets the
    /// last name "Customer". Never blank.
    /// </summary>
    public static (string FirstName, string LastName) NamesFromEmail(string email)
    {
        var localPart = email.Split('@', 2)[0];
        var words = localPart
            .Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Capitalize)
            .ToArray();

        return words.Length switch
        {
            0 => ("eShop", "Customer"),
            1 => (words[0], "Customer"),
            _ => (words[0], string.Join(' ', words.Skip(1))),
        };
    }

    private static string Capitalize(string word) =>
        word.Length == 0 ? word : char.ToUpperInvariant(word[0]) + word[1..];
}
