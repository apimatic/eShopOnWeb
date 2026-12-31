using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the caller's token into the shopper to bill.
/// </summary>
public class ShopperResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public ShopperResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <summary>Returns null when the token does not name a user.</summary>
    public async Task<Shopper?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        // User names are e-mail addresses, but the contact address can be changed separately from the profile page.
        var user = await _userManager.FindByNameAsync(userName);
        return new Shopper(userName, user?.Email ?? userName);
    }
}
