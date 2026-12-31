using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the authenticated caller into a billing shopper. The identity comes only from the token.
/// </summary>
public static class ShopperIdentity
{
    public static async Task<Shopper?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var tokenName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(tokenName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(tokenName);
        if (user?.UserName is null)
        {
            return null;
        }

        var email = user.Email ?? user.UserName;
        var localPart = email.Split('@')[0];

        // Keyed on the user name rather than the user id: ids are regenerated when the database is, which
        // would give the same person a second billing customer. eShopOnWeb keeps no first or last names.
        return new Shopper(
            user.Id,
            $"eshop:{user.UserName.ToLowerInvariant()}",
            email,
            string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart,
            "Shopper");
    }
}
