using System;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The eShopOnWeb shopper as the billing system sees them.</summary>
/// <param name="CustomerReference">
/// Stable, non-PII reference that identifies the shopper's Maxio customer (Maxio holds one customer per
/// reference). Derived deterministically from the user name so every request — and every app instance —
/// computes the same value.
/// </param>
public sealed record Shopper(string UserName, string Email, string FirstName, string LastName, string CustomerReference);

public interface IShopperDirectory
{
    /// <summary>Resolves the authenticated user (the token's name claim) into a billing shopper.</summary>
    Task<Shopper> ResolveAsync(string userName);

    /// <summary>The customer reference for a user name, without loading the profile.</summary>
    string CustomerReferenceFor(string userName);
}

/// <summary>Resolves shoppers from ASP.NET Core Identity (the same store the token was issued from).</summary>
public sealed class IdentityShopperDirectory : IShopperDirectory
{
    private const string ReferencePrefix = "eshop-";
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentityShopperDirectory(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public string CustomerReferenceFor(string userName)
    {
        var normalized = userName.Trim().ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return ReferencePrefix + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    public async Task<Shopper> ResolveAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email) && LooksLikeEmail(userName))
        {
            email = userName;
        }

        if (string.IsNullOrWhiteSpace(email) || !LooksLikeEmail(email))
        {
            throw new ShopperProfileException("Your account has no email address; one is required to set up billing.");
        }

        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;
        return new Shopper(userName, email, firstName, "eShopOnWeb Shopper", CustomerReferenceFor(userName));
    }

    private static bool LooksLikeEmail(string value) =>
        MailAddress.TryCreate(value, out var address) && address.Address == value;
}
