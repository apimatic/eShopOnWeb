using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Builds the "reference" values that tie billing records to eShopOnWeb users. The billing system
/// rejects a second record with the same reference, which is what makes sign-up idempotent across
/// retries, double-clicks, application instances and restarts without a local mapping table.
/// </summary>
public static class BillingReferences
{
    private const string Prefix = "eshopweb:";

    /// <summary>
    /// Keyed on the user name rather than the Identity user id: the in-memory provider issues
    /// new ids on every restart, which would create a second billing customer for the same person.
    /// </summary>
    public static string ForCustomer(string userName) => Prefix + userName.Trim().ToLowerInvariant();

    /// <summary>
    /// The reference for the next subscription to a plan. Ended subscriptions keep their reference
    /// reserved, so each new sign-up to the same plan takes the next generation number.
    /// </summary>
    public static int NextGeneration(string customerReference, string planHandle,
        IEnumerable<BillingSubscription> existing)
    {
        var prefix = SubscriptionPrefix(customerReference, planHandle);

        return existing
            .Select(s => s.Reference)
            .Where(r => r is not null && r.StartsWith(prefix, StringComparison.Ordinal))
            .Select(r => int.TryParse(r!.AsSpan(prefix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out var generation) ? generation : 0)
            .DefaultIfEmpty(0)
            .Max() + 1;
    }

    public static string ForSubscription(string customerReference, string planHandle, int generation) =>
        SubscriptionPrefix(customerReference, planHandle) + generation.ToString(CultureInfo.InvariantCulture);

    private static string SubscriptionPrefix(string customerReference, string planHandle) =>
        $"{customerReference}:{planHandle}:";
}
