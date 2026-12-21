using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the JWT caller to the local user. The storefront cookie cannot authenticate
/// PublicApi endpoints; the bearer token is the only source of identity here.
/// </summary>
public sealed class SubscriptionIdentityResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriptionIdentityResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<SubscriptionIdentity?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst("name")?.Value
            ?? principal.FindFirst("preferred_username")?.Value
            ?? principal.FindFirst("sub")?.Value;

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user?.UserName is null)
        {
            return null;
        }

        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        var givenName = email.Split('@')[0];
        return new SubscriptionIdentity(user.UserName, email, givenName, "eShopOnWeb");
    }
}
