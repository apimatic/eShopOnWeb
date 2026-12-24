using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Deterministic references used as idempotency keys in Maxio. Maxio enforces
/// uniqueness on customer and subscription references, so a repeated request
/// can never create duplicate billing records.
/// </summary>
public static class SubscriptionReferences
{
    private const int MaxReferenceLength = 200;

    public static string ForCustomer(string userId) => $"eshop-user-{userId}";

    public static string ForSubscription(string userId, string planHandle)
    {
        var reference = $"eshop-sub-{userId}-{planHandle}";
        if (reference.Length <= MaxReferenceLength)
        {
            return reference;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reference)))
            .ToLowerInvariant();
        return $"eshop-sub-{userId}-{hash}";
    }
}