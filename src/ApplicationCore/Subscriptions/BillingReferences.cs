using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Derives the references that tie eShopOnWeb users to billing records. The billing system rejects a
/// reference that is already in use, so deriving them deterministically is what makes enrollment
/// idempotent across retries, app instances and restarts, without a local mapping table.
/// </summary>
public static class BillingReferences
{
    public static string ForCustomer(string userName) => $"eshopweb-customer-{Hash(Normalize(userName))}";

    /// <summary>
    /// The reference for the shopper's next enrollment in a plan. Ended subscriptions keep their reference
    /// forever, so the newest earlier enrollment is part of the reference: concurrent requests agree on
    /// it, while subscribing again after a cancellation yields a fresh one.
    /// </summary>
    public static string ForNextSubscription(string userName, string planHandle, IEnumerable<CustomerSubscription> existing)
    {
        var prefix = $"eshopweb-subscription-{Hash($"{Normalize(userName)}\n{planHandle}")}-";

        // Matching on the prefix too covers enrollments that were later moved to another plan.
        var previousId = existing
            .Where(s => s.PlanHandle == planHandle || s.Reference?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .Select(s => s.Id)
            .DefaultIfEmpty(0)
            .Max();

        return $"{prefix}{previousId}";
    }

    // The token carries the user name as typed at sign-in, but Identity treats names case-insensitively.
    private static string Normalize(string userName) => userName.Trim().Normalize().ToUpperInvariant();

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
