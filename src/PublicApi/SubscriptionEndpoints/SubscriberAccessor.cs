using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the caller from the JWT. The token carries only the user name; the stable user id and email
/// come from Identity. Identity is never taken from the request body or route.
/// </summary>
public class SubscriberAccessor
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberAccessor(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<SubscriberIdentity?> ResolveAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await _userManager.FindByNameAsync(name);
        if (user is null) return null;
        return new SubscriberIdentity(user.Id, user.Email ?? user.UserName ?? name, user.UserName ?? name);
    }
}
