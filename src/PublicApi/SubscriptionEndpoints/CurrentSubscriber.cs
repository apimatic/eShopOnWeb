using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the caller from the bearer token. The token is the only source of identity, so one user
/// can never act on another's subscriptions.
/// </summary>
public class CurrentSubscriber
{
    private readonly UserManager<ApplicationUser> _userManager;

    public CurrentSubscriber(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>Null when the token does not name an existing user.</returns>
    public async Task<Subscriber?> FindAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(userName);
        return user?.UserName is null ? null : Subscriber.ForUser(user.UserName, user.Email);
    }
}
