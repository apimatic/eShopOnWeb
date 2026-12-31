using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberResolver
{
    /// <summary>
    /// The billing identity of the caller named by the token, or null if there is no such user.
    /// </summary>
    public static async Task<Subscriber?> FindSubscriberAsync(this UserManager<ApplicationUser> userManager,
        ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name)) return null;

        var user = await userManager.FindByNameAsync(name);
        if (user?.UserName is null) return null;

        // The stored user name, not the one typed at sign-in, so casing cannot create a second
        // customer. The user id is not used because the in-memory store regenerates it on restart.
        var reference = user.UserName.ToLowerInvariant();
        var email = user.Email ?? user.UserName;

        // Identity holds no personal name, and Maxio requires one.
        var at = email.IndexOf('@');
        var firstName = at > 0 ? email[..at] : email;

        return new Subscriber(reference, email, firstName, "eShopOnWeb");
    }
}
