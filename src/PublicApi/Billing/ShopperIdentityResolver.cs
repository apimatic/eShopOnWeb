using System;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maps the authenticated caller (the JWT carries only the user name and roles) to the billing identity.
/// </summary>
/// <remarks>
/// The Maxio customer reference is an opaque hash of Identity's normalized user name, which Identity keeps
/// unique and this app never changes. It is stable across restarts and databases (the Identity user id is
/// not: with the in-memory store it is regenerated on every start), and keeps e-mail addresses out of the
/// lookup URL and our logs, where the reference appears.
/// </remarks>
public class ShopperIdentityResolver
{
    public const string ReferencePrefix = "eshop-";

    private readonly UserManager<ApplicationUser> _userManager;

    public ShopperIdentityResolver(UserManager<ApplicationUser> userManager) => _userManager = userManager;

    /// <returns>The identity, or null when the token names no known user.</returns>
    public virtual async Task<BillingCustomerIdentity?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(userName))
            return null;

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
            return null;

        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email! : user.UserName ?? userName;

        // ApplicationUser carries no personal names; Maxio requires first/last name, so derive a
        // readable placeholder from the e-mail local part.
        var at = email.IndexOf('@');
        var firstName = at > 0 ? email[..at] : email;

        var normalized = user.NormalizedUserName ?? _userManager.NormalizeName(user.UserName ?? userName);
        return new BillingCustomerIdentity(ReferenceFor(normalized), email, firstName, "Shopper");
    }

    /// <summary>The deterministic customer reference for a normalized user name.</summary>
    public static string ReferenceFor(string normalizedUserName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUserName));
        return ReferencePrefix + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }
}
