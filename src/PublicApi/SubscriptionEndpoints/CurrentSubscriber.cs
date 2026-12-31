using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the caller of a subscription endpoint from the bearer token.
/// </summary>
public class CurrentSubscriber
{
    private readonly UserManager<ApplicationUser> _userManager;

    public CurrentSubscriber(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>The caller, or null when the token does not belong to an existing user (anymore).</returns>
    public async Task<Subscriber?> GetAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(userName) ? null : await _userManager.FindByNameAsync(userName);

        return user?.UserName is null ? null : new Subscriber(user.UserName, user.Email ?? user.UserName);
    }
}
