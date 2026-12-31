using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// The references Maxio objects are created with. They are derived only from the user name (this codebase's
/// buyer id) and the plan, so they can be recomputed when local data is lost. The name is hashed to keep
/// email addresses out of references and logs.
/// </summary>
internal static class MaxioReferences
{
    public static string Customer(BillingUser user) => $"eshop-cus-{UserKey(user)}";

    /// <summary>Common to all subscriptions this user ever had to the plan. Complete it with <see cref="Subscription"/>.</summary>
    public static string SubscriptionPrefix(BillingUser user, string planHandle) =>
        $"eshop-sub-{Hash($"{UserKey(user)}|{planHandle}")}-";

    /// <summary>A new number is used when a user subscribes again after an earlier subscription ended.</summary>
    public static string Subscription(string prefix, int number) =>
        prefix + number.ToString(CultureInfo.InvariantCulture);

    /// <summary>The number of a reference with this prefix, or 0 when it is not one of ours.</summary>
    public static int NumberOf(string? reference, string prefix) =>
        reference != null &&
        reference.StartsWith(prefix, StringComparison.Ordinal) &&
        int.TryParse(reference.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : 0;

    private static string UserKey(BillingUser user) => Hash(user.UserName.ToUpperInvariant());

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32].ToLowerInvariant();
}
