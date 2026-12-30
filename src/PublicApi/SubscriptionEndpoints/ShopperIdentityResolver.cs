using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the JWT principal into the shopper a billing call acts for. The identity is the token's name claim
/// (what <c>IdentityTokenClaimService</c> issues); never anything from the request body or route.
/// </summary>
public static class ShopperIdentityResolver
{
    /// <returns>The shopper, or <c>null</c> when the token names no existing account.</returns>
    public static async Task<ShopperIdentity?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(userName)) return null;

        var account = await userManager.FindByNameAsync(userName);
        if (account is null) return null;

        return new ShopperIdentity(account.UserName ?? userName, account.Email);
    }
}
