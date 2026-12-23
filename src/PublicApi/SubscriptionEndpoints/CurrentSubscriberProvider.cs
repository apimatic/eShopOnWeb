using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the shopper behind the bearer token of the current request.
/// </summary>
public interface ICurrentSubscriberProvider
{
    /// <summary>Returns <c>null</c> when the token does not identify an existing eShopOnWeb user.</summary>
    Task<Subscriber?> GetAsync(ClaimsPrincipal principal);
}

public class CurrentSubscriberProvider : ICurrentSubscriberProvider
{
    private readonly UserManager<ApplicationUser> _userManager;

    public CurrentSubscriberProvider(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Subscriber?> GetAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        // The token carries the name the caller signed in with. Going through the identity store confirms the
        // account still exists and yields its canonical user name and e-mail address, so "DemoUser@..." and
        // "demouser@..." are one subscriber.
        var user = await _userManager.FindByNameAsync(userName);
        if (user?.UserName is null)
        {
            return null;
        }

        return Subscriber.ForUser(user.UserName, user.Email);
    }
}
