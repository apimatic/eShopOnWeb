using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Derives the references under which eShopOnWeb records are stored in the billing system.
/// They are deterministic and the billing system enforces their uniqueness, which is what makes
/// subscribing idempotent across double-clicks, app instances and restarts without a local mapping table.
/// </summary>
public static class BillingReference
{
    /// <summary>
    /// The user name is the identity eShopOnWeb keys baskets and orders on, and unlike the
    /// identity row id it survives re-seeding. It is hashed to bound its length and character set.
    /// </summary>
    public static string ForCustomer(string userName)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToUpperInvariant()));
        return $"eshopweb-{Convert.ToHexString(hash, 0, 16).ToLowerInvariant()}";
    }

    /// <summary>
    /// Returns the first free reference for a plan. The trailing number only advances once an earlier
    /// subscription has ended, so concurrent requests compute the same value and all but one are refused.
    /// </summary>
    public static string ForSubscription(string customerReference, string planHandle, IEnumerable<CustomerSubscription> existing)
    {
        var taken = existing.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var sequence = 1;
        string reference;
        do
        {
            reference = $"{customerReference}-{planHandle}-{sequence++}";
        } while (taken.Contains(reference));

        return reference;
    }
}
