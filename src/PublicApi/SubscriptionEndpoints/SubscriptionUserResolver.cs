using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the caller's eShopOnWeb identity (from the JWT) into a
/// <see cref="MaxioSubscriber"/> used to ensure/locate the Maxio customer.
/// </summary>
internal static class SubscriptionUserResolver
{
    public static async Task<MaxioSubscriber?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        // The JWT issued by this API carries the user name; check the common claim forms.
        var userName = principal.FindFirstValue(ClaimTypes.Name)
                       ?? principal.FindFirstValue("name")
                       ?? principal.FindFirstValue("unique_name")
                       ?? principal.FindFirstValue(ClaimTypes.Upn)
                       ?? principal.Identity.Name;

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        var email = user.Email ?? user.UserName ?? $"{user.Id}@eshopweb.local";
        var (firstName, lastName) = SplitName(email, user.UserName);

        return new MaxioSubscriber
        {
            UserId = user.Id,
            Email = email,
            FirstName = firstName,
            LastName = lastName
        };
    }

    /// <summary>
    /// Derives a first/last name from the user's email (local part) since IdentityUser
    /// carries no display name. "john.doe@example.com" -> ("john", "doe");
    /// otherwise the local part is the first name and a generic last name is used.
    /// </summary>
    private static (string FirstName, string LastName) SplitName(string email, string? userName)
    {
        var source = email;
        var at = source.IndexOf('@');
        if (at > 0)
        {
            source = source[..at];
        }

        var parts = source.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return (parts[0], string.Join(' ', parts[1..]));
        }

        return (source, "Subscriber");
    }
}