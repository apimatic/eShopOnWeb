using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the JWT caller (identified by name claim) to an eShopOnWeb user.
/// The billing provider never sees the bearer token or the password.
/// </summary>
public sealed class CurrentSubscriberResolver
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public CurrentSubscriberResolver(IHttpContextAccessor httpContextAccessor, UserManager<ApplicationUser> userManager)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
    }

    public async Task<SubscriptionSubscriber?> ResolveAsync()
    {
        var userName = _httpContextAccessor.HttpContext?.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        var email = user.Email ?? userName;
        var givenName = email.Split('@')[0];
        if (string.IsNullOrWhiteSpace(givenName))
        {
            givenName = "eShopOnWeb";
        }

        return new SubscriptionSubscriber(user.Id, email, givenName, "Subscriber");
    }
}
