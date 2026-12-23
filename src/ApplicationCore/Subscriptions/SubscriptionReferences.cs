using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Builds the identifiers that tie billing records to eShopOnWeb users. They are derived rather than
/// stored, so the link survives restarts and is the same on every instance.
/// </summary>
public static class SubscriptionReferences
{
    private const string Prefix = "eshopweb";

    // The user name, not the Identity id: it is what the access token carries, and it stays the same
    // when the Identity store is re-seeded.
    public static string ForCustomer(string userName) => $"{Prefix}:{userName.ToLowerInvariant()}";

    /// <summary>
    /// The billing system rejects a second subscription with the same reference, even after the first one
    /// is canceled. Numbering them means concurrent requests collide while a later re-subscribe does not.
    /// </summary>
    public static string ForSubscription(string customerReference, string planHandle, int sequence) =>
        string.Create(CultureInfo.InvariantCulture, $"{customerReference}:{planHandle}:{sequence}");

    public static int NextSequence(IEnumerable<CustomerSubscription> existing, string customerReference, string planHandle)
    {
        var prefix = $"{customerReference}:{planHandle}:";

        return existing
            .Select(s => s.Reference is not null
                         && s.Reference.StartsWith(prefix, System.StringComparison.Ordinal)
                         && int.TryParse(s.Reference.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                ? n
                : 0)
            .DefaultIfEmpty(0)
            .Max() + 1;
    }
}
