using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the caller's token into the shopper to bill. The token only carries the user name, so the email
/// address comes from the user's account.
/// </summary>
public class ShopperResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public ShopperResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>Null when the token does not identify a user.</returns>
    public async Task<Shopper?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(userName);

        // eShopOnWeb registers users with their email address as user name.
        return new Shopper(userName, string.IsNullOrWhiteSpace(user?.Email) ? userName : user.Email);
    }
}
