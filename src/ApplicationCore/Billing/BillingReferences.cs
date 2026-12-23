using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Deterministic references sent to the billing provider. They are derived only from what the request is for
/// (who, which plan) — never random — so a repeated request maps onto the same provider record, and they are
/// short, ASCII and free of personal data (the buyer id is typically an e-mail address, so it is hashed).
/// </summary>
public static class BillingReferences
{
    public static string ForCustomer(string buyerId) =>
        "eshop-cus-" + Hash(Normalize(buyerId));

    public static string ForSubscription(string customerReference, string planHandle) =>
        "eshop-sub-" + Hash(customerReference + "\n" + planHandle);

    // Same normalization ASP.NET Core Identity applies to user names, so casing differences in a token
    // never produce a second customer.
    private static string Normalize(string buyerId) => buyerId.Trim().ToUpperInvariant();

    private static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes, 0, 16).ToLowerInvariant();
    }
}
