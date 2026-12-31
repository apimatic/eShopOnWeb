using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the caller's token into the subscriber known to billing. Identity always comes from the
/// token, never from the request.
/// </summary>
public class SubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>Null when the token names no user in the identity store.</returns>
    public async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(name);
        if (user?.UserName is null)
        {
            return null;
        }

        // Keyed on the user name: unlike the Identity id it survives a restart and re-seed.
        var reference = user.UserName.ToLowerInvariant();
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;

        // eShopOnWeb users have no name fields; billing requires them, so derive from the email.
        var parts = email.Split('@')[0].Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var firstName = parts.Length > 0 ? Capitalize(parts[0]) : "eShop";
        var lastName = parts.Length > 1 ? Capitalize(parts[^1]) : "Shopper";

        return new Subscriber(reference, email, firstName, lastName);
    }

    private static string Capitalize(string value) => char.ToUpperInvariant(value[0]) + value[1..];
}
