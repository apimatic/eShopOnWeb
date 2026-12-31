using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Derives the references that identify our records in the billing system. The billing system rejects a
/// second record with the same reference, so deriving them deterministically is what makes subscribing
/// idempotent - across double-clicks, retries, restarts and multiple application instances.
/// </summary>
public static class BillingReferences
{
    /// <summary>
    /// The user name is hashed so references have a bounded length, need no escaping, and do not put an
    /// email address into request URLs (and hence logs). User names are case-insensitive.
    /// </summary>
    public static string ForCustomer(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant()));
        return $"eshopweb-{Convert.ToHexString(hash)[..32].ToLowerInvariant()}";
    }

    /// <summary>
    /// Reference for the shopper's next subscription to a plan. An ended subscription keeps its reference,
    /// so each re-subscribe uses the next number in sequence.
    /// </summary>
    public static string ForNextSubscription(string customerReference, string planHandle, IEnumerable<Subscription> existing)
    {
        var prefix = $"{customerReference}-{planHandle}-";
        var last = existing
            .Where(s => s.Reference?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
            .Select(s => int.TryParse(s.Reference![prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();

        return prefix + (last + 1).ToString(CultureInfo.InvariantCulture);
    }
}
