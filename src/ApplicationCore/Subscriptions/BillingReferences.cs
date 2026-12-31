using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Derives the keys that link eShop users to billing records. They are deterministic so that no
/// local mapping table is needed and repeated requests resolve to the same records.
/// </summary>
public static class BillingReferences
{
    // The user name (not the Identity user id) is used because it is what the access token carries,
    // and it survives a re-seeded or in-memory identity store whereas generated ids do not.
    public static string ForCustomer(string userName) => $"eshop:{userName.Trim().ToLowerInvariant()}";

    /// <summary>
    /// The billing system accepts a subscription reference only once, so two requests racing to
    /// create "the next subscription to this plan" produce the same value and only one can win.
    /// The sequence moves past references already used, which allows subscribing again after cancelling.
    /// </summary>
    public static string ForSubscription(string customerReference, string planHandle,
        IEnumerable<CustomerSubscription> existing)
    {
        var prefix = $"{customerReference}:{planHandle}:";
        var last = existing
            .Select(s => s.Reference)
            .Where(r => r is not null && r.StartsWith(prefix, StringComparison.Ordinal))
            .Select(r => int.TryParse(r!.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();

        return prefix + (last + 1).ToString(CultureInfo.InvariantCulture);
    }
}
