using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Deterministic references make customer and subscription creation idempotent even when
/// two requests race: Maxio enforces one customer/subscription per reference per site.
/// </summary>
internal static class SubscriptionReferences
{
    public static string ForCustomer(string userKey) => $"eshop:{Normalize(userKey)}";

    public static string ForSubscription(string userKey, string planHandle)
        => $"{ForCustomer(userKey)}:{Normalize(planHandle)}";

    private static string Normalize(string value) => value.Trim().ToLowerInvariant();
}
