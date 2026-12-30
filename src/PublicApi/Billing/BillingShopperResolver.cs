using System;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Turns the JWT caller into the shopper the billing system knows. The customer reference is derived from
/// the token's user name (the identity the token carries), hashed so it is stable across restarts and
/// database re-seeds yet carries no e-mail into the billing system's reference or our logs.
/// </summary>
public sealed class BillingShopperResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public BillingShopperResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>The shopper, or null when the token names no known user.</returns>
    public async Task<BillingShopper?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(userName))
            return null;

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
            return null;

        return new BillingShopper(CustomerReferenceFor(userName), user.Email ?? userName);
    }

    public static string CustomerReferenceFor(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToUpperInvariant()));
        return "eshop-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }
}
