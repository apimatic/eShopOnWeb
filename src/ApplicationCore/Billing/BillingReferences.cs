using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Derives the references this application gives its customers and subscriptions at the billing provider.
/// They are deterministic, so a repeated request computes the same one, and hashed, so they carry no personal data.
/// Changing the format orphans every existing customer: treat it as a stored contract.
/// </summary>
public static class BillingReferences
{
    public static string ForCustomer(string userName) =>
        "eshop-" + Hash(userName.Trim().ToUpperInvariant());

    /// <summary>
    /// The reference for the shopper's next subscription to a plan. A repeated request gets the same value until
    /// that subscription exists and is listed; a new one is only reached after an earlier subscription.
    /// </summary>
    public static int NextGeneration(string customerReference, string planHandle, IEnumerable<CustomerSubscription> existing)
    {
        var prefix = SubscriptionPrefix(customerReference, planHandle);
        return existing
            .Select(s => s.Reference)
            .Where(r => r != null && r.StartsWith(prefix, StringComparison.Ordinal))
            .Select(r => int.TryParse(r![prefix.Length..], out var generation) ? generation : 0)
            .DefaultIfEmpty(0)
            .Max() + 1;
    }

    public static string ForSubscription(string customerReference, string planHandle, int generation) =>
        SubscriptionPrefix(customerReference, planHandle) + generation;

    private static string SubscriptionPrefix(string customerReference, string planHandle) =>
        "eshop-sub-" + Hash($"{customerReference}|{planHandle}") + "-";

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32].ToLowerInvariant();
}
