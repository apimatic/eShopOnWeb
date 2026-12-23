using System;
using System.Security.Cryptography;
using System.Text;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Derives the references this application sends to the billing provider. They are deterministic - the
/// same buyer and plan always give the same reference - because every lookup, duplicate check and
/// reconciliation depends on finding the same record again.
/// </summary>
public static class BillingReferences
{
    private const string Prefix = "eshop-";

    /// <summary>
    /// The billing-provider customer reference for an eShop buyer. Derived from the user name (the identity
    /// the API token carries), case-insensitively, and hashed so no e-mail address ends up in the
    /// provider's reference field, in URLs or in logs.
    /// </summary>
    public static string ForCustomer(string buyerId)
    {
        Guard.Against.NullOrWhiteSpace(buyerId, nameof(buyerId));
        var normalized = buyerId.Trim().ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Prefix + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>One subscription per customer and plan: the reference is the pair.</summary>
    public static string ForSubscription(string customerReference, string productHandle)
    {
        Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));
        Guard.Against.NullOrWhiteSpace(productHandle, nameof(productHandle));
        return customerReference + "-" + productHandle;
    }
}
