using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Builds the application-supplied references that link billing records to eShopOnWeb users.
/// The billing system rejects duplicate references, so because these are deterministic, they are what
/// makes customer and subscription creation idempotent - across retries, restarts and app instances.
/// </summary>
public static class BillingReferences
{
    private const string PREFIX = "eshop:";
    private const int MAX_LENGTH = 255;

    public static string ForCustomer(string userName) => Fit($"{PREFIX}{Normalize(userName)}");

    /// <param name="sequence">1 for a first subscription, incremented each time an ended one is replaced.</param>
    public static string ForSubscription(string userName, string planHandle, int sequence) =>
        Fit($"{PREFIX}{Normalize(userName)}:{Normalize(planHandle)}:{sequence}");

    // User names are case-insensitive in ASP.NET Core Identity, but the token carries whatever casing
    // was typed at login.
    private static string Normalize(string value) => value.Trim().ToLowerInvariant();

    private static string Fit(string reference) => reference.Length <= MAX_LENGTH
        ? reference
        : $"{PREFIX}sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reference)))}";
}
