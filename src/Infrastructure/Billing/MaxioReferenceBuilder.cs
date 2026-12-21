using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Deterministic references stored in Maxio. They are the durable userId (and plan) mapping:
/// Maxio's customer and subscription reference fields are unique values supplied by the app,
/// so repeated requests cannot create duplicates even if the API is called twice.
/// </summary>
public static class MaxioReferenceBuilder
{
    public static string Customer(string userKey) => "eshop:" + Normalize(userKey, nameof(userKey));

    public static string Subscription(string userKey, string planHandle) =>
        Customer(userKey) + ":" + Normalize(planHandle, nameof(planHandle));

    private static string Normalize(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{parameterName} must be supplied.", parameterName);
        }

        var trimmed = value.Trim();
        if (trimmed.Length <= 80)
        {
            return trimmed;
        }

        // Keep references bounded without logging or storing any secret material.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
