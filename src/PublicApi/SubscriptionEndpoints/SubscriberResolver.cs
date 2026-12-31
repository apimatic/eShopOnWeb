using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriberResolver
{
    /// <summary>The shopper named by the token, or null when there is no such user.</summary>
    Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal);
}

public class SubscriberResolver : ISubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrEmpty(userName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user?.UserName is null)
        {
            return null;
        }

        // The user name, like the buyer id of orders and baskets, identifies the shopper. It survives
        // restarts of the in-memory identity store, unlike the generated user id.
        var reference = user.UserName.ToLowerInvariant();
        var email = user.Email ?? user.UserName;

        // Billing requires a first and last name, which eShopOnWeb does not collect.
        return new Subscriber(reference, email, email.Split('@')[0], "Shopper");
    }
}
