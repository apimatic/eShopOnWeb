using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the calling user from the JWT principal and derives the deterministic
/// Maxio reference values used to keep eShopOnWeb users and Maxio customers/subscriptions
/// in one-to-one correspondence (idempotency: a double-click never creates duplicates).
/// </summary>
internal static class SubscriptionUserIdentity
{
    /// <summary>
    /// The stable identifier for the caller (their user name / e-mail from the token).
    /// </summary>
    public static string? GetUserKey(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value;
        return string.IsNullOrWhiteSpace(name) ? user.Identity?.Name : name;
    }

    /// <summary>
    /// Maxio customer reference for an eShopOnWeb user. Maxio enforces uniqueness of the
    /// reference per site, which makes customer creation idempotent.
    /// </summary>
    public static string GetCustomerReference(string userKey) => $"eshop-{userKey}";

    /// <summary>
    /// Derives a non-blank first name for the Maxio customer from the user's e-mail-style
    /// user name (Maxio rejects customers without a last name).
    /// </summary>
    public static string GetFirstName(string userKey)
    {
        var localPart = userKey.Split('@')[0];
        var namePart = SplitNameParts(localPart)[0];
        return namePart;
    }

    /// <summary>
    /// Derives a non-blank last name for the Maxio customer (see <see cref="GetFirstName"/>).
    /// Falls back to the e-mail domain when the local part has no second name component.
    /// </summary>
    public static string GetLastName(string userKey)
    {
        var parts = SplitNameParts(userKey.Split('@')[0]);
        return parts.Count > 1 ? parts[1] : userKey.Split('@')[^1];
    }

    private static List<string> SplitNameParts(string localPart)
        => localPart.Split(new[] { '.', '-', '_' }, StringSplitOptions.RemoveEmptyEntries)
                    .ToList();

    /// <summary>
    /// Maxio subscription reference for an eShopOnWeb user + plan combination.
    /// </summary>
    public static string GetSubscriptionReference(string userKey, string planHandle)
        => $"eshop-sub-{userKey}-{planHandle}";
}