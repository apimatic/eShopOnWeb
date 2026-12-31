using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Derives the references this application gives its records in the billing system. They depend only on
/// who is subscribing and to what, so any request, on any instance, after any restart, arrives at the
/// same reference. They are hashed because references show up in URLs and logs.
/// </summary>
public static class BillingReferences
{
    public static string ForCustomer(string userName) => $"eshop-cust-{Hash(Normalize(userName))}";

    /// <summary>
    /// The reference for the next subscription to a plan. A sequence number is appended so that a shopper
    /// whose earlier subscription ended can subscribe again.
    /// </summary>
    public static string ForNextSubscription(string userName, string planHandle, IEnumerable<CustomerSubscription> existing)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var prefix = $"eshop-sub-{Hash($"{Normalize(userName)}|{planHandle}")}-";
        var highest = existing.Select(s => SequenceOf(s.Reference, prefix)).DefaultIfEmpty(0).Max();

        return prefix + (highest + 1).ToString(CultureInfo.InvariantCulture);
    }

    private static int SequenceOf(string? reference, string prefix) =>
        reference is not null
        && reference.StartsWith(prefix, StringComparison.Ordinal)
        && int.TryParse(reference.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)
            ? sequence
            : 0;

    // The token carries the user name in whatever casing was typed at sign-in; Identity treats them as one user.
    private static string Normalize(string userName) =>
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName)).Trim().ToUpperInvariant();

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).Substring(0, 32).ToLowerInvariant();
}
