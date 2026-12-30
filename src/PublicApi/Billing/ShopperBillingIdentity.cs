using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maps the authenticated caller (JWT) to the <see cref="BillingCustomer"/> Maxio knows them as.
/// The token carries only the user name (<see cref="ClaimTypes.Name"/>), so that is the identity: the customer
/// reference is derived from it deterministically and never from anything the caller sends in the request.
/// </summary>
public sealed class ShopperBillingIdentity
{
    public const string ReferencePrefix = "eshop-user:";

    private readonly UserManager<ApplicationUser> _userManager;

    public ShopperBillingIdentity(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <summary>Returns null when the principal carries no usable identity or the user no longer exists.</summary>
    public async Task<BillingCustomer?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.FindFirstValue(ClaimTypes.Name)?.Trim();
        if (string.IsNullOrEmpty(userName))
            return null;

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
            return null;

        var email = string.IsNullOrWhiteSpace(user.Email) ? userName : user.Email.Trim();
        var (first, last) = NamesFrom(email);
        return new BillingCustomer(ReferenceFor(userName), email, first, last);
    }

    /// <summary>The stable Maxio customer reference for an eShopOnWeb user name.</summary>
    public static string ReferenceFor(string userName) => ReferencePrefix + userName.Trim().ToLowerInvariant();

    // eShopOnWeb users carry no first/last name; Maxio requires both, so derive them from the email's local part.
    private static (string First, string Last) NamesFrom(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        static string Title(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
        return parts.Length switch
        {
            0 => ("eShop", "Shopper"),
            1 => (Title(parts[0]), "Shopper"),
            _ => (Title(parts[0]), Title(string.Join(" ", parts[1..]))),
        };
    }
}
