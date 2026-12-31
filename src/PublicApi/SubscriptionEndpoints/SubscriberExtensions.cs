using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriberExtensions
{
    /// <summary>
    /// The billing identity of the user named by the token, or null if that user no longer exists.
    /// </summary>
    /// <remarks>
    /// The reference is the stored user name, which is also how eShopOnWeb keys baskets and orders. Unlike the
    /// Identity user id it survives a restart with the in-memory database, so a restart cannot create a second
    /// billing customer for the same shopper.
    /// </remarks>
    public static async Task<Subscriber?> FindSubscriberAsync(this UserManager<ApplicationUser> userManager,
        ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name)) return null;

        var user = await userManager.FindByNameAsync(name);
        if (user?.UserName is null) return null;

        var email = user.Email ?? user.UserName;
        var (firstName, lastName) = NameFromEmail(email);

        return new Subscriber(user.UserName.ToLowerInvariant(), email, firstName, lastName);
    }

    // eShopOnWeb does not collect names, but a billing customer needs both.
    private static (string FirstName, string LastName) NameFromEmail(string email)
    {
        var parts = email.Split('@')[0].Split(new[] { '.', '_', '-', '+' }, 2, StringSplitOptions.RemoveEmptyEntries);

        return parts.Length switch
        {
            2 => (parts[0], parts[1]),
            1 => (parts[0], "Shopper"),
            _ => ("eShop", "Shopper")
        };
    }
}
