using System;
using System.Security.Cryptography;
using System.Text;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The shopper a billing operation is performed for.
/// </summary>
public class Subscriber
{
    public Subscriber(string userName, string email)
    {
        UserName = Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Email = Guard.Against.NullOrWhiteSpace(email, nameof(email));
        BillingReference = CreateBillingReference(userName);
    }

    public string UserName { get; }
    public string Email { get; }

    /// <summary>
    /// The key that ties the shopper to their customer record in the billing system. It is derived from the
    /// user name rather than stored, so it needs no local mapping table and every instance computes the same
    /// value. User names are case-insensitive in ASP.NET Core Identity, so the casing must not matter here:
    /// a token issued to "Demo@x.com" and one issued to "demo@x.com" are the same shopper.
    /// </summary>
    public string BillingReference { get; }

    private static string CreateBillingReference(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToUpperInvariant()));
        return $"eshop-{Convert.ToHexString(hash, 0, 16).ToLowerInvariant()}";
    }
}
