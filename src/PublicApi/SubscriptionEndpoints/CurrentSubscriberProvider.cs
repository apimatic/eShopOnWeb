using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the shopper behind the bearer token. The token carries only the user name the
/// caller signed in with, so the account is loaded to get its canonical user name and email.
/// </summary>
public class CurrentSubscriberProvider
{
    private readonly UserManager<ApplicationUser> _userManager;

    public CurrentSubscriberProvider(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>The shopper, or null when the token does not belong to an existing account.</returns>
    public async Task<Subscriber?> FindAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user?.UserName is null)
        {
            return null;
        }

        return new Subscriber(user.UserName, user.Email ?? string.Empty);
    }
}
