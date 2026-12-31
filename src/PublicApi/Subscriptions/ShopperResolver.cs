using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Turns the JWT principal into the shopper the billing provider knows.</summary>
public class ShopperResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public ShopperResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <summary>Returns null when the token does not name an existing user.</summary>
    public async Task<Shopper?> ResolveAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(name);
        if (user?.UserName is null)
        {
            return null;
        }

        // The token carries the name as typed at sign-in, so the reference comes from the stored user name.
        // It is used rather than the user id because it is the same across database re-seeds.
        var reference = user.UserName.ToLowerInvariant();
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;

        // eShop keeps no personal names, which Maxio requires.
        return new Shopper(reference, email, email.Split('@')[0], "eShopOnWeb");
    }
}

public static class ShopperHttpContextExtensions
{
    public static Task<Shopper?> GetShopperAsync(this HttpContext context) =>
        context.RequestServices.GetRequiredService<ShopperResolver>().ResolveAsync(context.User);
}
