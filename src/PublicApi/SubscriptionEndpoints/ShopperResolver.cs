using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Resolves the caller from the JWT (which only carries the user name) to the stable eShop user id.</summary>
public static class ShopperResolver
{
    public static async Task<Shopper> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await userManager.FindByNameAsync(name);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionException(401, "Unknown user.");
        return new Shopper(user.Id, user.Email);
    }
}
