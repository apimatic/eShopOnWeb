using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The references this shop gives its records at the billing provider. They are derived, never random or
/// stored: the same shopper always maps to the same customer, even after the local database is lost.
/// </summary>
public static class BillingReferences
{
    /// <summary>The user name is hashed because references travel in URLs and logs, and it is an email address.</summary>
    public static string ForCustomer(string userName)
    {
        var normalized = userName.Trim().ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "eshop-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <param name="ordinal">
    /// Tells apart successive subscriptions of one customer to one plan. Concurrent requests must arrive at the
    /// same number, so that they compete for one reference.
    /// </param>
    public static string ForSubscription(string customerReference, string planHandle, int ordinal) =>
        string.Create(CultureInfo.InvariantCulture, $"{customerReference}-{planHandle}-{ordinal}");
}
