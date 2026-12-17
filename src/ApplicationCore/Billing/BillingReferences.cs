using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public static class BillingReferences
{
    private const string Prefix = "eshop";
    private const int MaxReferenceLength = 255;

    public static string ForCustomer(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("User name is required.", nameof(userName));
        }

        var reference = $"{Prefix}:{userName.Trim().ToLowerInvariant()}";
        return reference.Length <= MaxReferenceLength ? reference : $"{Prefix}:{Hash(reference)}";
    }

    public static string ForSubscription(string customerReference, string planHandle)
    {
        if (string.IsNullOrWhiteSpace(customerReference))
        {
            throw new ArgumentException("Customer reference is required.", nameof(customerReference));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("Plan handle is required.", nameof(planHandle));
        }

        var reference = $"{customerReference}:{planHandle.Trim().ToLowerInvariant()}";
        return reference.Length <= MaxReferenceLength ? reference : $"{Prefix}:{Hash(reference)}";
    }

    private static string Hash(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
