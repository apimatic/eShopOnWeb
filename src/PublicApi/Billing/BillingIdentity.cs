using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Deterministic identifiers that tie an eShopOnWeb user to their Maxio records.
/// </summary>
public static class BillingIdentity
{
    private const string CustomerReferencePrefix = "eshop-";

    /// <summary>
    /// The Maxio customer reference for a user: a stable hash of the normalised user name. It is derived
    /// from the user name, not <c>ApplicationUser.Id</c>, because the in-memory identity store re-creates
    /// users with new ids on every start. Hashing keeps it short ASCII and keeps the e-mail out of logs.
    /// </summary>
    public static string CustomerReferenceFor(string userName)
    {
        var normalized = userName.Trim().ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return CustomerReferencePrefix + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>
    /// The subscription claim key — also sent to Maxio as the subscription's <c>reference</c>, so a write
    /// whose outcome is unknown can be found again. One live subscription per user per plan.
    /// </summary>
    public static string SubscriptionClaimKeyFor(string customerReference, string planHandle) =>
        $"{customerReference}-{planHandle}";

    /// <summary>
    /// Maxio requires first and last names; eShopOnWeb users only have a user name / e-mail. Names are
    /// derived from the e-mail local part ("jane.doe@x" → "Jane" "Doe"; "demouser@x" → "Demouser" "Shopper").
    /// </summary>
    public static (string FirstName, string LastName) NamesFor(string email)
    {
        var at = email.IndexOf('@');
        var local = at > 0 ? email[..at] : email;
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
        {
            return ("eShop", "Shopper");
        }

        var first = Title(parts[0]);
        var last = parts.Length > 1 ? Title(string.Join(' ', parts[1..])) : "Shopper";
        return (first, last);
    }

    private static string Title(string value) =>
        CultureInfo.InvariantCulture.TextInfo.ToTitleCase(value.ToLowerInvariant());
}
