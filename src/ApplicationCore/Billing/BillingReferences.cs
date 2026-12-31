using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The references this shop gives its customers and subscriptions at the billing provider.
/// They derive only from the username, plan and attempt, so they can be recomputed at any time -
/// also after local records are lost - and carry no personal data into URLs or logs.
/// </summary>
public static class BillingReferences
{
    public static string ForCustomer(string userName)
    {
        var shopperKey = userName.Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(shopperKey));
        return "eshop-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    public static string ForSubscription(string customerReference, string planHandle, int attempt) =>
        string.Create(CultureInfo.InvariantCulture, $"{PlanPrefix(customerReference, planHandle)}{attempt}");

    public static bool IsForPlan(string? subscriptionReference, string customerReference, string planHandle)
    {
        var prefix = PlanPrefix(customerReference, planHandle);
        return subscriptionReference is not null
            && subscriptionReference.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(subscriptionReference.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private static string PlanPrefix(string customerReference, string planHandle) => $"{customerReference}-{planHandle}-";
}
