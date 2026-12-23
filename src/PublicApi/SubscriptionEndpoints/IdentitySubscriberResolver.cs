using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class IdentitySubscriberResolver : ISubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentitySubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Subscriber?> ResolveAsync(ClaimsPrincipal user)
    {
        // Tokens issued by api/authenticate carry the user name (ClaimTypes.Name) and roles — no user id.
        var userName = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var applicationUser = await _userManager.FindByNameAsync(userName);
        if (applicationUser?.UserName is null)
        {
            return null;
        }

        // The user name is the buyer id the store already keys baskets and orders on, and — unlike the
        // identity store's generated user id — it is the same after the in-memory database is re-seeded.
        return new Subscriber(applicationUser.UserName, applicationUser.Email ?? applicationUser.UserName);
    }
}
