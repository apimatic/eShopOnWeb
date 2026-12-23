using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the caller's token into the subscriber to bill.
/// </summary>
public class SubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <summary>
    /// Returns null when the token names no existing account; tokens outlive accounts deleted after they were issued.
    /// </summary>
    public async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(userName) ? null : await _userManager.FindByNameAsync(userName);

        return user?.UserName is null ? null : new Subscriber(user.UserName, user.Email ?? user.UserName);
    }
}
