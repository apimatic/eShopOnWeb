using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Derives the references that tie eShopOnWeb users to billing records. They are deterministic, and the
/// billing provider rejects duplicates, so concurrent or repeated requests can never create a second record.
/// Hashing keeps them within the provider's 255 character limit whatever the user name.
/// </summary>
public static class BillingReferences
{
    // Based on the user name, like the BuyerId of baskets and orders. It must not change once customers exist.
    public static string ForCustomer(string userName) =>
        $"eshoponweb-user-{Hash(userName.Trim().ToUpperInvariant())}";

    /// <param name="sequence">
    /// 1 for the first subscription to the plan. The references of ended subscriptions stay taken,
    /// so each re-subscription needs the next number.
    /// </param>
    public static string ForSubscription(string customerReference, string planHandle, int sequence) =>
        $"eshoponweb-sub-{Hash($"{customerReference}|{planHandle.ToLowerInvariant()}")}-{sequence}";

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..40].ToLowerInvariant();
}
