using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the caller's token into the shopper to bill. The identity only ever comes from the token.
/// </summary>
public class CurrentSubscriber
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public CurrentSubscriber(IHttpContextAccessor httpContextAccessor, UserManager<ApplicationUser> userManager)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
    }

    /// <returns>Null if the token does not name a user.</returns>
    public async Task<Subscriber?> GetAsync()
    {
        var userName = _httpContextAccessor.HttpContext?.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        // Shoppers can change their email address, but keep the user name they registered with, which is an email
        // address as well.
        var user = await _userManager.FindByNameAsync(userName);
        return new Subscriber(userName, string.IsNullOrWhiteSpace(user?.Email) ? userName : user.Email);
    }
}
