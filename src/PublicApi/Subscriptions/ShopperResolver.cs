using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Resolves the signed-in shopper from the JWT. The user id claim is used as
/// the stable key for the Maxio customer reference; the Identity store supplies
/// an authoritative email address for customer creation.
/// </summary>
public sealed class ShopperResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public ShopperResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<SubscriptionShopper> ResolveAsync(ClaimsPrincipal principal)
    {
        var idClaim = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var nameClaim = principal.FindFirstValue(ClaimTypes.Name);

        ApplicationUser? user = null;
        if (!string.IsNullOrWhiteSpace(idClaim))
        {
            user = await _userManager.FindByIdAsync(idClaim);
        }

        if (user is null && !string.IsNullOrWhiteSpace(nameClaim))
        {
            user = await _userManager.FindByNameAsync(nameClaim);
        }

        var userId = user?.Id ?? idClaim ?? nameClaim;
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new UnauthorizedAccessException("The authenticated token does not identify a shopper.");
        }

        var email = user?.Email ?? user?.UserName ?? nameClaim ?? userId;
        var displayName = user?.UserName ?? nameClaim ?? userId;
        return new SubscriptionShopper(userId, email, displayName);
    }
}
