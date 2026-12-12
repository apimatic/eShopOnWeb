using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>The authenticated caller, taken from the JWT — never from the request body.</summary>
public sealed record SubscriberIdentity(string UserName, string Email)
{
    /// <summary>
    /// Resolves the caller from the token's name claim. The e-mail comes from the identity store when the user exists
    /// there; eShop user names are e-mail addresses, so the name is the fallback. Null when the token carries no name.
    /// </summary>
    public static async Task<SubscriberIdentity?> ResolveAsync(HttpContext httpContext)
    {
        var userName = httpContext.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var userManager = httpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.FindByNameAsync(userName);
        var email = string.IsNullOrWhiteSpace(user?.Email) ? userName : user!.Email!;
        return new SubscriberIdentity(user?.UserName ?? userName, email);
    }
}
