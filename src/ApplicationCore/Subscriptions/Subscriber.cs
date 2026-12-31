using System;
using System.Security.Cryptography;
using System.Text;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The shopper as the billing system needs to know them.
/// </summary>
public record Subscriber(string CustomerReference, string Email, string FirstName, string LastName)
{
    public const string ReferencePrefix = "eshoponweb:";
    public const int MaxReferenceLength = 255;

    /// <summary>
    /// Builds a subscriber from an eShopOnWeb account. The billing customer is keyed on the user name,
    /// the same buyer identity eShopOnWeb uses for baskets and orders. It survives restarts, unlike the
    /// Identity user id under the in-memory provider, so no local mapping has to be stored.
    /// </summary>
    public static Subscriber FromAccount(string userName, string? email)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        // User names are case-insensitive in Identity, and the token carries whatever casing was typed.
        var reference = ReferencePrefix + userName.Trim().ToLowerInvariant();
        if (reference.Length > MaxReferenceLength)
        {
            reference = ReferencePrefix + "sha256:" + Hash(reference);
        }

        var address = string.IsNullOrWhiteSpace(email) ? userName : email;
        var at = address.IndexOf('@');

        // Billing requires a first and last name, which eShopOnWeb accounts do not capture.
        return new Subscriber(reference, address, at > 0 ? address[..at] : address, "Shopper");
    }

    internal static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
