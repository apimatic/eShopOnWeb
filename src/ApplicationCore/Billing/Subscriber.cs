using System;
using System.Security.Cryptography;
using System.Text;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>The eShop user in the shape the billing provider needs.</summary>
public record Subscriber(string Reference, string Email, string FirstName, string LastName)
{
    private const string ReferencePrefix = "eshop-";
    private const string PlaceholderLastName = "(eShop customer)";

    /// <summary>
    /// The reference is derived from the normalized user name, the same stable key baskets and orders use. The
    /// Identity id is regenerated whenever the in-memory store restarts, which would create a second customer.
    /// It is hashed so that no email address ends up in URLs or logs.
    /// </summary>
    public static Subscriber FromUser(string normalizedUserName, string email)
    {
        Guard.Against.NullOrWhiteSpace(normalizedUserName, nameof(normalizedUserName));
        Guard.Against.NullOrWhiteSpace(email, nameof(email));

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUserName))).ToLowerInvariant();
        var localPart = email.Split('@')[0];

        // The provider requires both names and eShop collects neither.
        return new Subscriber(ReferencePrefix + hash[..32], email,
            string.IsNullOrWhiteSpace(localPart) ? email : localPart, PlaceholderLastName);
    }
}
