using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Identifiers we give to provider records. They are derived, never random, so that repeating a
/// request addresses the same record. Hashing keeps the shopper's email out of URLs and logs.
/// </summary>
internal static class BillingReferences
{
    public const string CustomerKind = "customer";
    public const string SubscriptionKind = "subscription";

    /// <param name="normalizedUserName">
    /// The user name, not the user id: the id changes whenever an in-memory identity store restarts.
    /// </param>
    public static string ForCustomer(string normalizedUserName) =>
        "eshop-" + Hash(normalizedUserName)[..32];

    /// <param name="lastEndedSubscriptionId">
    /// The shopper's latest ended subscription to this plan, or 0: subscribing again after a
    /// cancellation is a new subscription, a double click is not.
    /// </param>
    public static string ForSubscription(string customerReference, string planHandle, int lastEndedSubscriptionId) =>
        "eshop-sub-" + Hash($"{customerReference}\n{planHandle}\n{lastEndedSubscriptionId}")[..32];

    /// <summary>The site is part of the key, so claims made against one Maxio site do not affect another.</summary>
    public static string ClaimKey(MaxioSettings settings, string kind, string reference) =>
        Hash($"{(settings.HasBaseUrl ? settings.BaseUrl!.Trim() : settings.Subdomain!.Trim()).ToLowerInvariant()}\n{kind}\n{reference}");

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
