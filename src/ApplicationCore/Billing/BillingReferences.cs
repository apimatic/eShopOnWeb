using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Deterministic references under which this application's records are stored in the billing system.
/// They are derived from the user name, the only identity in the access token, so the same shopper
/// resolves to the same records even when the local database has been lost.
/// </summary>
public static class BillingReferences
{
    public static string ForCustomer(string userName) =>
        $"eshop-{Hash(userName.Trim().ToUpperInvariant(), 32)}";

    /// <summary>
    /// The reference for the shopper's next subscription to a plan. Two attempts at the same purchase
    /// compute the same value; subscribing again after a subscription has ended yields a new one.
    /// </summary>
    public static string ForNextSubscription(string customerReference, SubscriptionPlan plan,
        IEnumerable<CustomerSubscription> existing)
    {
        var prefix = $"{customerReference}-{Hash($"{plan.FamilyHandle}/{plan.Handle}", 8)}-";
        var highest = existing
            .Select(subscription => subscription.Reference)
            .Where(reference => reference is not null && reference.StartsWith(prefix, StringComparison.Ordinal))
            .Select(reference => int.TryParse(reference![prefix.Length..], NumberStyles.None,
                CultureInfo.InvariantCulture, out var number) ? number : 0)
            .DefaultIfEmpty(0)
            .Max();

        return prefix + (highest + 1).ToString(CultureInfo.InvariantCulture);
    }

    private static string Hash(string value, int length) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..length].ToLowerInvariant();
}
