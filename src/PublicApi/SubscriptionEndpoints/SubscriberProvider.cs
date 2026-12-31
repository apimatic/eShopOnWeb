using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Determines who a subscription request is made for. This is always the caller identified by the token.
/// </summary>
public class SubscriberProvider
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberProvider(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>Null when the token does not identify a user.</returns>
    public async Task<Subscriber?> GetSubscriberAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        // User names are email addresses when users register, but the address can be changed afterwards.
        var user = await _userManager.FindByNameAsync(userName);
        return new Subscriber(userName, string.IsNullOrWhiteSpace(user?.Email) ? userName : user.Email);
    }
}
