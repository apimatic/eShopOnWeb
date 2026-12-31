using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Builds the external references that tie billing records to eShopOnWeb users. The provider
/// enforces that references are unique, which makes these deterministic values the durable
/// guard against duplicate customers and subscriptions, across restarts and app instances.
/// </summary>
public static class BillingReferences
{
    // The user name, not the identity user id: it is what the access token carries, and it is
    // stable when the identity database is re-created (which changes every user id).
    public static string ForCustomer(string userName) =>
        $"eshop:{userName.Trim().ToLowerInvariant()}";

    /// <summary>
    /// Reference for the next subscription to a plan. Ended subscriptions keep their reference,
    /// so signing up again needs the next number in the sequence.
    /// </summary>
    public static string ForNextSubscription(
        string customerReference,
        string planHandle,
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
