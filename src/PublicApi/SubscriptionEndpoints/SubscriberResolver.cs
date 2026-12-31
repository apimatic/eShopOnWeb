using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps the caller's token to the stored eShopOnWeb user.
/// </summary>
public class SubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>Null when the token names no existing user.</returns>
    public async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        // The token carries the name as typed at sign-in; the stored one is canonical.
        var user = await _userManager.FindByNameAsync(name);

        return user?.UserName is null ? null : new Subscriber(user.UserName, user.Email ?? user.UserName);
    }
}
