using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The references eShopOnWeb gives to billing records. The billing system keeps references unique,
/// which makes them the durable guard against creating anything twice.
/// </summary>
public static class BillingReferences
{
    private const int MaxReadableUserNameLength = 128;

    /// <summary>
    /// Based on the user name rather than the Identity user id, because ids are regenerated when the
    /// identity store is re-seeded (for example on every restart of the in-memory database).
    /// </summary>
    public static string ForCustomer(string userName)
    {
        var normalized = userName.Trim().ToLowerInvariant();
        if (normalized.Length > MaxReadableUserNameLength)
        {
            normalized = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        }

        return $"eshop:{normalized}";
    }

    /// <param name="sequence">1 for the first subscription to a plan, 2 after that one has ended, and so on.</param>
    public static string ForSubscription(string customerReference, string planHandle, int sequence) =>
        $"{customerReference}:{planHandle}:{sequence}";
}
