using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Deterministic keys sent to Maxio as <c>reference</c> values. They are what makes the subscribe flow
/// idempotent across double-clicks, retries, multiple tabs and restarts: the same user (and plan) always
/// yields the same reference, and Maxio's record carrying it is the single source of truth.
/// </summary>
public static class BillingReferences
{
    /// <summary>
    /// The Maxio customer reference for an eShopOnWeb user, derived from the JWT user name (the only stable
    /// identity the token carries). Hashed so no email address travels in lookup query strings.
    /// </summary>
    public static string CustomerReference(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName)) throw new ArgumentException("A user name is required.", nameof(userName));
        // Same normalization ASP.NET Identity uses for user names (case-insensitive).
        return "eshop-cus-" + Hash(userName.Trim().ToUpperInvariant());
    }

    /// <summary>The subscription reference for one customer subscribing to one plan.</summary>
    public static string SubscriptionReference(string customerReference, string planHandle)
        => "eshop-sub-" + Hash(customerReference + "\n" + planHandle);

    /// <summary>
    /// Maxio requires first and last names; eShopOnWeb users only have a user name and email.
    /// First name = the email's local part, last name = a fixed marker identifying the source app.
    /// </summary>
    public static (string FirstName, string LastName) NameFor(BillingUser user)
    {
        var source = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        var at = source.IndexOf('@');
        var local = (at > 0 ? source[..at] : source).Trim();
        if (local.Length == 0) local = "eShopOnWeb";
        var first = char.ToUpper(local[0], CultureInfo.InvariantCulture) + local[1..];
        return (first, "(eShopOnWeb)");
    }

    private static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes, 0, 16).ToLowerInvariant(); // 128 bits — collision-safe, short
    }
}
