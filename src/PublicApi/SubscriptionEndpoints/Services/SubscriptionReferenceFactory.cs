using System;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Services;

/// <summary>
/// Derives the app-private references written to Maxio. The values are deterministic from the
/// caller's identity and plan, so search and reconciliation always use exactly the value written.
/// </summary>
public static class SubscriptionReferenceFactory
{
    private const string CustomerPrefix = "eshop:";
    private const string SubscriptionPrefix = "eshop-sub:";

    public static string CustomerReference(string userName) =>
        CustomerPrefix + Normalize(userName);

    public static string SubscriptionReference(string userName, string planHandle) =>
        SubscriptionPrefix + Normalize(userName) + ":" + Normalize(planHandle);

    /// <summary>
    /// The token carries a user name (the seeded users' email) and no given/family name, so the
    /// display name is derived deterministically from the email local part. No personal data is
    /// invented and no name is ever read from a request body.
    /// </summary>
    public static (string FirstName, string LastName) DeriveCustomerName(string userName)
    {
        var localPart = Normalize(userName).Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);

        var first = parts.Length > 0 ? Capitalize(parts[0]) : "eShop";
        var last = parts.Length > 1 ? Capitalize(string.Join(" ", parts.Skip(1))) : "Subscriber";
        return (first, last);
    }

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];

    private static string Normalize(string value) =>
        value.Trim().ToLowerInvariant();
}
